using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;

namespace Lightwarden;

// (plugin 1.94.0, add-on 1.93.0; CF) "Its ground from the game's collision": the low-ground mist's ground, floor by floor, from the game's
// own collision (the rays the feet and the steps already use: BGCollisionModule.RaycastMaterialFilter), not from what the screen shows.
//
// Why: with the terrain (1.85.0) the open ground was known, but everything standing on it (rocks, decks, bridges, floors) was still
// learnt from the screen, a cell taking the lowest ground-like thing seen in it so far. A cell with one floor over another (a rock
// that overhangs and the ground under it) was the rock's top while only that was in view and the ground once that came into view: the
// mist moved as he moved (his words of Nov 19 14:01: "there's got to be a way to fix this ground mist. Like have it actually map the
// worldspace"; and 15:00, asked which floor: "on both, but if it causes issues, let's prioritize ground").
//
// What: for each 4 m cell within 64 m of the camera, five rays straight down (the cell's middle and four points 1.2 m from it), each
// followed through every surface it meets (started again 0.3 m under the last hit, within the tall-roof search span under the first). A ray's floors are its
// hits that face up (a normal's y over 0.35), those less than 1.5 m under the one before taken as the same floor. The cell keeps
//   lo: the centre ray's lowest floor, or a representative of three agreeing rays if the centre missed, and
//   hi: the top floor, when at least three of the five rays have a floor 1.5 m or more over their lowest and those tops agree
//       within 2.5 m (a rock's top, a deck, a bridge; not a post or a trunk one ray happens to meet).
// The ground map takes one of the two (the window's x), the mist lies on the other too (y; the add-on's SecondAt): the top where
// the ground under the player is at its height or over it (he stands on it or above it), else the lowest. So standing on the pier the
// pier is the ground and the beach under it the second floor; under it, the other way round.
// Sent in MistTerrain's window (its shared memory, byte 40 = 1: floors); cells not gathered yet, and cells with no supported floor, remain unknown.
//
// The game streams its collision in as he moves, so a far cell can be gathered before the rock on it has loaded: a cell is gathered
// again once he is at half the distance it was last gathered from (so at most seven times). Rays are cast only in the plugin's frame
// update, as the feet's are, for at most a quarter of a millisecond a frame, nearest cells first.
// Not known without the game (the status line is there to tell): whether a ray started inside a closed rock meets its underside,
// and whether zones keep unseen blocking shapes over roofs (the mist would lie on their tops: untick "On the other floor too").
internal sealed unsafe class MistFloors
{
    public const uint AddonMinor = 193;
    private const int N = 256;
    private const float Cell = 4f;
    public const int Radius = 16; // 64 m covers the 48 m render distance.
    public const float Gap = MistFloorSelection.Gap;                 // m: floors nearer than this are one floor
    private const float RoofHeight = 500f;          // maximum shelter clearance above each floor
    public const float Depth = RoofHeight + 64f;                // m: how far under a ray's first hit its floors count
    public const float UpMin = 0.35f;              // a hit is a floor when its normal's y is over this
    public const double BudgetMs = 0.25;
    private const float Step = 0.3f, RayLen = 1200f;

    private readonly float[] lo = new float[N * N], hi = new float[N * N];
    private readonly int[] keyX = new int[N * N], keyZ = new int[N * N];
    private readonly byte[] state = new byte[N * N];      // 0 not gathered, 1 nothing there, 2 one floor, 3 two
    private readonly byte[] roof = new byte[N*N]; // low/high votes in low/high nibbles
    private readonly byte[] from = new byte[N * N];       // the distance (cells) it was last gathered from
    private readonly (short Dx, short Dz)[] order;
    private int at, scanX = int.MinValue, scanZ, refX = int.MinValue, refZ;
    private uint zone = uint.MaxValue;
    private readonly long[] sampledAt = new long[N*N];
    private long nextSweep;
    private bool broken;
    private float refY = float.NaN, sentRefY = float.NaN;

    public bool Dirty { get; private set; }
    public int Gathered { get; private set; }
    public int TwoFloors { get; private set; }
    public int RaysLast { get; private set; }
    public double MsLast { get; private set; }
    public long RaysTotal { get; private set; }
    public bool Broken => broken;
    public bool Second = true;                     // the option "On the other floor too"

    public MistFloors()
    {
        var l = new List<(short, short)>();
        for (var dz = -Radius; dz <= Radius; dz++)
            for (var dx = -Radius; dx <= Radius; dx++)
                if (dx * dx + dz * dz <= Radius * Radius) l.Add(((short)dx, (short)dz));
        l.Sort((a, b) => (a.Item1 * a.Item1 + a.Item2 * a.Item2).CompareTo(b.Item1 * b.Item1 + b.Item2 * b.Item2));
        order = l.ToArray();
    }

    public void Reset()
    {
        Array.Clear(state); Array.Clear(from); nextSweep=0;
        at = 0; scanX = int.MinValue; refX = int.MinValue; Gathered = TwoFloors = RaysLast = 0; MsLast = 0; Dirty = false;
        refY = sentRefY = float.NaN;
    }

    private static int Slot(int x, int z) => ((z & (N - 1)) * N) + (x & (N - 1));

    private static bool Ray(float x, float y, float z, out float hy, out float ny)
    {
        hy = ny = 0f;
        if (!BGCollisionModule.RaycastMaterialFilter(new Vector3(x, y, z), new Vector3(0f, -1f, 0f), out var hit, RayLen)) return false;
        hy = hit.Point.Y;
        // RaycastHit.Normal is not populated for every mesh collider. Use the
        // returned triangle's winding, never an invented up normal or feet Y.
        Vector3 n = hit.Normal;
        if (!(n.LengthSquared() > 1e-8f)) n = Vector3.Cross(hit.V2 - hit.V1, hit.V3 - hit.V1);
        ny = n.LengthSquared() > 1e-8f ? Vector3.Normalize(n).Y : 0f;
        return float.IsFinite(hy) && float.IsFinite(ny) && hy <= y + 0.01f && hy >= y-RayLen-.01f;
    }

    /// <summary>One ray's floors: its top floor and its lowest (the same: one floor). False: it met nothing.</summary>
    public bool RoofCoverage {get;set;} = true;
    private int Column(float x, float y0, float z, out float top, out float low,out bool topRoof,out bool lowRoof)
    {
        top = low = 0f; topRoof=lowRoof=false;
        Span<float> overhead=stackalloc float[8]; int blockers=0;
        var y = y0; var n = 0; var rays = 0;
        float first = 0f, last = 0f;
        for (var i = 0; i < 8; i++)
        {
            rays++;
            if (!Ray(x, y, z, out var hy, out var ny)) break;
            if (i == 0) first = hy;
            else if (first - hy > Depth) break;
            if (ny > UpMin)
            {
                bool covered=false;
                for(int j=blockers-1;j>=0;j--) {float clearance=overhead[j]-hy;
                    if(clearance<Gap)continue; covered=clearance<=RoofHeight;break;}
                if (n == 0) { top = low = last = hy; topRoof=lowRoof=covered; n = 1; }
                else if (last - hy >= Gap) { low = last = hy; lowRoof=covered; n++; }
            }
            if(RoofCoverage && MathF.Abs(ny)>UpMin) overhead[blockers++]=hy;
            y = hy - Step;
        }
        RaysLast += rays;
        // Without an upward-facing hit we have not observed a floor.
        return n;
    }

    private void Gather(int cx, int cz, float y0, byte dist)
    {
        var s = Slot(cx, cz); sampledAt[s]=Environment.TickCount64;
        var was = keyX[s] == cx && keyZ[s] == cz ? state[s] : (byte)0;
        float mx = (cx + 0.5f) * Cell, mz = (cz + 0.5f) * Cell;
        Span<float> tops = stackalloc float[5];
        Span<float> lows = stackalloc float[5];
        Span<bool> lowRoof=stackalloc bool[5], topRoof=stackalloc bool[5];
        for (var k = 0; k < 5; k++)
        {
            float x = mx + (k == 0 ? 0f : ((k & 1) != 0 ? 1.2f : -1.2f)), z = mz + (k == 0 ? 0f : (k > 2 ? 1.2f : -1.2f));
            bool hit = Column(x, y0, z, out var top, out var low,out topRoof[k],out lowRoof[k]) != 0;
            lows[k] = hit ? low : float.NaN;
            tops[k] = hit && top - low >= Gap ? top : float.NaN;
        }
        // Selection sorts its scratch arrays; retain original column pairing for votes.
        Span<float> ls=stackalloc float[5], ts=stackalloc float[5]; lows.CopyTo(ls); tops.CopyTo(ts);
        byte st = MistFloorSelection.Select(ls, ts, out float l, out float h);
        byte votes=0;if(RoofCoverage && st>=2){int lVotes=MistFloorSelection.RoofVotes(l,lows,tops,lowRoof,topRoof);
            int hVotes=st==3?MistFloorSelection.RoofVotes(h,lows,tops,lowRoof,topRoof):lVotes;
            votes=(byte)(lVotes|(hVotes<<4));}
        bool changed = roof[s]!=votes || st!=was || (st>=2 && (MathF.Abs(l-lo[s])>.001f || MathF.Abs(h-hi[s])>.001f));
        roof[s]=votes;
        if (was >= 2) Gathered--;
        if (was == 3) TwoFloors--;
        keyX[s] = cx; keyZ[s] = cz; state[s] = st; from[s] = dist; lo[s] = l; hi[s] = h;
        if (st >= 2) Gathered++;
        if (st == 3) TwoFloors++;
        if(changed) Dirty = true;
    }

    /// <summary>Once a frame, on the game's thread. cam: the camera (the map's middle); feet: the player; terrainHi: the terrain's
    /// highest in the cell at a world point (NaN: not known), so a ray under a mountain starts over it.</summary>
    public void Frame(uint zoneNow, Vector3 cam, Vector3? feet, Func<float, float, float> terrainHi)
    {
        RaysLast = 0; MsLast = 0;
        if (broken) return;
        if (zoneNow != zone) { Reset(); zone = zoneNow; }
        if (BGCollisionModule.Addresses.RaycastMaterialFilter.Value == 0) { broken = true; return; }
        var fw = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance();
        if (fw == null || fw->BGCollisionModule == null || !float.IsFinite(cam.X + cam.Y + cam.Z)) return;
        var t0 = Stopwatch.GetTimestamp();
        // the ground under the player (not his feet: flying or in a jump the floors under him stay the ground)
        var baseY = cam.Y;
        if (feet is { } f && float.IsFinite(f.X + f.Y + f.Z))
        {
            baseY = f.Y;
            var ry = Ray(f.X, f.Y + 0.5f, f.Z, out var gy, out _) ? gy : f.Y;
            RaysLast++;
            if (!float.IsFinite(refY) || MathF.Abs(ry - refY) > 0.25f) refY = ry;
            if (TwoFloors > 0 && (!float.IsFinite(sentRefY) || MathF.Abs(refY - sentRefY) > 0.5f)) Dirty = true;
        }
        int cx = (int)MathF.Floor(cam.X / Cell), cz = (int)MathF.Floor(cam.Z / Cell);
        if (scanX == int.MinValue || Math.Abs(cx - scanX) >= 2 || Math.Abs(cz - scanZ) >= 2) { scanX = cx; scanZ = cz; at = 0; }
        refX = cx; refZ = cz;
        var budget = (long)(BudgetMs * 0.001 * Stopwatch.Frequency);
        long now=Environment.TickCount64;
        if(at>=order.Length && now>=nextSweep){at=0;nextSweep=now+1000;}
        var looked = 0;
        while (at < order.Length && looked < 30000)
        {
            var (dx, dz) = order[at];
            int x = scanX + dx, z = scanZ + dz;
            var s = Slot(x, z);
            var d = (int)MathF.Min(MathF.Sqrt(dx * dx + dz * dz), 250f);
            // (gathered, and not from more than twice as far as he is now: kept)
            if (keyX[s] == x && keyZ[s] == z && state[s] != 0 && now-sampledAt[s] < (state[s]==1?5000:20000) && from[s] <= Math.Max(2 * d, 2)) { at++; looked++; continue; }
            if ((looked & 3) == 0 && Stopwatch.GetTimestamp() - t0 > budget) break;
            float wx = (x + 0.5f) * Cell, wz = (z + 0.5f) * Cell;
            var th = terrainHi(wx, wz);
            Gather(x, z, MathF.Max(baseY, float.IsFinite(th) ? th : baseY) + Depth, (byte)d);
            at++; looked++;
        }
        RaysTotal += RaysLast;
        MsLast = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
    }

    /// <summary>Write the entire collision-authoritative window. Neither misses nor unvisited cells inherit visual terrain.</summary>
    public int Overlay(float[] window, byte[] covers, int cx, int cz)
    {
        var known = 0;
        int x0 = cx - N / 2, z0 = cz - N / 2;
        var ry = refY;
        for (var z = z0; z < z0 + N; z++)
            for (var x = x0; x < x0 + N; x++)
            {
                var s = Slot(x, z); var j = 2 * s;
                covers[s]=0;
                if (keyX[s] == x && keyZ[s] == z && state[s] >= 2)
                {
                    if (state[s] == 3 && Second)
                    {
                        var onTop = float.IsFinite(ry) && ry > hi[s] - 1f;
                        window[j] = onTop ? hi[s] : lo[s]; window[j + 1] = onTop ? lo[s] : hi[s];
                    }
                    else if (state[s] == 3) { var onTop = float.IsFinite(ry) && ry > hi[s] - 1f; window[j] = window[j + 1] = onTop ? hi[s] : lo[s]; }
                    else window[j] = window[j + 1] = lo[s];
                    covers[s]=roof[s]; // sorted height order (publisher sorts the grid before sending)
                    if(state[s]==3&&!Second){int v=window[j]==hi[s]?roof[s]>>4:roof[s]&15; covers[s]=(byte)(v*17);}
                    known++;
                }
                else { window[j] = MistTerrainMath.Unknown; window[j + 1] = -MistTerrainMath.Unknown; }
            }
        sentRefY = ry; Dirty = false;
        return known;
    }

    /// <summary>The line under the box.</summary>
    public string Line(Vector3? feet)
    {
        if (broken) return "The game's collision rays aren't available in this game version: the ground as before.";
        var inv = CultureInfo.InvariantCulture;
        var s = string.Format(inv, "Floors from the game's collision: {0} of {1} cells round you gathered, {2} with two floors", Gathered, order.Length, TwoFloors);
        s += at >= order.Length ? "; all done here." : string.Format(inv, "; gathering ({0} rays last frame, {1:0.00} ms).", RaysLast, MsLast);
        if (feet is { } f && float.IsFinite(f.X + f.Y + f.Z))
        {
            int x = (int)MathF.Floor(f.X / Cell), z = (int)MathF.Floor(f.Z / Cell);
            var k = Slot(x, z);
            if (keyX[k] == x && keyZ[k] == z && state[k] >= 2)
                s += state[k] == 3
                    ? string.Format(inv, " Under you: floors at {0:0.0} m and {1:0.0} m; your feet {2:0.0} m.", lo[k], hi[k], f.Y)
                    : string.Format(inv, " Under you: one floor at {0:0.0} m; your feet {1:0.0} m.", lo[k], f.Y);
            else s += keyX[k] == x && keyZ[k] == z && state[k] == 1 ? " Under you: no supported floor." : " Under you: not gathered yet.";
        }
        return s;
    }
}
