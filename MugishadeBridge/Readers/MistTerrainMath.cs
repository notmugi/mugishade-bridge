using System;
using System.Collections.Generic;

namespace Lightwarden;

// (plugin 1.85.0, add-on 1.85.0) The mist's ground from the zone's terrain: the arithmetic (no game, no files, so it can be tested on
// its own: Base\analysis\round-1850\tests\mistterrain-test.cs). A terrain plate's triangles become, per 4 m cell of the world (the
// add-on's ground map's cells: fog.hpp kGroundCell, world cell I = floor(x / 4)), the lowest and the highest point of the plate's top
// surface there: the surface is sampled once a metre (the highest triangle over each sample point: what one sees from above, not a
// cave's floor under it nor an overhang's underside), and a cell keeps the lowest and highest of its 16 samples. The lowest is the
// mist's ground (the foot of a slope inside the cell, as the add-on's own "lowest seen" is); the two together tell the add-on whether
// a surface the screen showed there is the terrain itself (within them: the terrain's value is used, the same from every view) or
// something standing on it (a deck, a bridge, a floor: the screen's value stays).
internal static class MistTerrainMath
{
    public const float Cell = 4f;          // m: the add-on's ground map's cell
    public const int Sub = 4;              // samples a cell each way (one a metre)
    public const int Window = 256;         // cells across the window sent (the add-on's map is 128 across: its cells are all inside
                                           // while its centre is within 64 cells of this one's)
    public const float Unknown = 3.0e38f;  // a cell with no terrain: lowest +Unknown, highest -Unknown (highest < lowest)
    public const float UpMin = 0.05f;      // a triangle counts when its normal's y is over this share of its length (not upright)
    public const float MaxSpan = 4096f;    // m: a plate wider than this isn't a plate (a file read wrong)

    /// <summary>A plate's cells: world cells X0.., Z0.., W x H; per cell the lowest and highest of its top surface's samples and how
    /// many of its 16 sample points had any surface (0: none).</summary>
    public sealed class Grid
    {
        public int X0, Z0, W, H, Known;
        public float[] Min = Array.Empty<float>(), Max = Array.Empty<float>();
        public byte[] N = Array.Empty<byte>();
    }

    /// <summary>Where a plate's vertices are: 1 round the plate's own place (its middle at x z: they are moved there), 2 in the world
    /// already. By which of the two puts the vertices' middle nearer the plate's.</summary>
    public static int PlaceRule(IReadOnlyList<(float[] Pos, uint[] Idx)> meshes, float x, float z)
    {
        float x0 = float.MaxValue, x1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
        foreach (var (pos, _) in meshes)
            for (var i = 0; i + 2 < pos.Length; i += 3)
            {
                if (!float.IsFinite(pos[i] + pos[i + 2])) continue;
                x0 = MathF.Min(x0, pos[i]); x1 = MathF.Max(x1, pos[i]); z0 = MathF.Min(z0, pos[i + 2]); z1 = MathF.Max(z1, pos[i + 2]);
            }
        if (x1 < x0) return 1;
        float mx = 0.5f * (x0 + x1), mz = 0.5f * (z0 + z1);
        var local = MathF.Max(MathF.Abs(mx), MathF.Abs(mz));
        var world = MathF.Max(MathF.Abs(mx - x), MathF.Abs(mz - z));
        return local <= world ? 1 : 2;
    }

    /// <summary>The triangles (positions x y z a vertex, three indices a triangle), moved by (ox, oz) on the level, into a grid of
    /// cells; null when nothing of them counts.</summary>
    public static Grid? Rasterize(IReadOnlyList<(float[] Pos, uint[] Idx)> meshes, float ox, float oz)
    {
        float bx0 = float.MaxValue, bx1 = float.MinValue, bz0 = float.MaxValue, bz1 = float.MinValue;
        foreach (var (pos, idx) in meshes)
        {
            var nv = (uint)(pos.Length / 3);
            for (var t = 0; t + 2 < idx.Length; t += 3)
            {
                uint ia = idx[t], ib = idx[t + 1], ic = idx[t + 2];
                if (ia >= nv || ib >= nv || ic >= nv) continue;
                if (!Counts(pos, ia, ib, ic)) continue;
                for (var k = 0; k < 3; k++)
                {
                    var i = (int)idx[t + k] * 3;
                    bx0 = MathF.Min(bx0, pos[i]); bx1 = MathF.Max(bx1, pos[i]); bz0 = MathF.Min(bz0, pos[i + 2]); bz1 = MathF.Max(bz1, pos[i + 2]);
                }
            }
        }
        if (bx1 < bx0 || bx1 - bx0 > MaxSpan || bz1 - bz0 > MaxSpan) return null;
        bx0 += ox; bx1 += ox; bz0 += oz; bz1 += oz;
        if (!(MathF.Abs(bx0) < 1e6f && MathF.Abs(bx1) < 1e6f && MathF.Abs(bz0) < 1e6f && MathF.Abs(bz1) < 1e6f)) return null;
        var g = new Grid { X0 = (int)MathF.Floor(bx0 / Cell), Z0 = (int)MathF.Floor(bz0 / Cell) };
        g.W = (int)MathF.Floor(bx1 / Cell) - g.X0 + 1; g.H = (int)MathF.Floor(bz1 / Cell) - g.Z0 + 1;
        int sw = g.W * Sub, sh = g.H * Sub;
        const float step = Cell / Sub;
        float sx0 = g.X0 * Cell, sz0 = g.Z0 * Cell;
        var top = new float[sw * sh];
        Array.Fill(top, float.NegativeInfinity);
        foreach (var (pos, idx) in meshes)
        {
            var nv = (uint)(pos.Length / 3);
            for (var t = 0; t + 2 < idx.Length; t += 3)
            {
                uint ia = idx[t], ib = idx[t + 1], ic = idx[t + 2];
                if (ia >= nv || ib >= nv || ic >= nv) continue;
                if (!Counts(pos, ia, ib, ic)) continue;
                float ax = pos[ia * 3] + ox, ay = pos[ia * 3 + 1], az = pos[ia * 3 + 2] + oz;
                float bx = pos[ib * 3] + ox, by = pos[ib * 3 + 1], bz = pos[ib * 3 + 2] + oz;
                float cx = pos[ic * 3] + ox, cy = pos[ic * 3 + 1], cz = pos[ic * 3 + 2] + oz;
                var area = (bx - ax) * (cz - az) - (cx - ax) * (bz - az);
                if (!(MathF.Abs(area) > 1e-9f)) continue;
                var inv = 1f / area;
                // the sample points inside its box on the level (a sample i is at sx0 + (i + 0.5) step)
                var i0 = Math.Max(0, (int)MathF.Ceiling((MathF.Min(ax, MathF.Min(bx, cx)) - sx0) / step - 0.5f));
                var i1 = Math.Min(sw - 1, (int)MathF.Floor((MathF.Max(ax, MathF.Max(bx, cx)) - sx0) / step - 0.5f));
                var j0 = Math.Max(0, (int)MathF.Ceiling((MathF.Min(az, MathF.Min(bz, cz)) - sz0) / step - 0.5f));
                var j1 = Math.Min(sh - 1, (int)MathF.Floor((MathF.Max(az, MathF.Max(bz, cz)) - sz0) / step - 0.5f));
                for (var j = j0; j <= j1; j++)
                {
                    var pz = sz0 + (j + 0.5f) * step;
                    for (var i = i0; i <= i1; i++)
                    {
                        var px = sx0 + (i + 0.5f) * step;
                        var w0 = ((bx - px) * (cz - pz) - (cx - px) * (bz - pz)) * inv;
                        var w1 = ((cx - px) * (az - pz) - (ax - px) * (cz - pz)) * inv;
                        var w2 = 1f - w0 - w1;
                        if (w0 < -1e-4f || w1 < -1e-4f || w2 < -1e-4f) continue;   // (the edges count for both sides: no cracks)
                        var y = w0 * ay + w1 * by + w2 * cy;
                        var k = j * sw + i;
                        if (y > top[k]) top[k] = y;
                    }
                }
            }
        }
        var n = g.W * g.H;
        g.Min = new float[n]; g.Max = new float[n]; g.N = new byte[n];
        for (var cz = 0; cz < g.H; cz++)
            for (var cx = 0; cx < g.W; cx++)
            {
                float lo = float.MaxValue, hi = float.MinValue; var c = 0;
                for (var j = 0; j < Sub; j++)
                    for (var i = 0; i < Sub; i++)
                    {
                        var y = top[(cz * Sub + j) * sw + cx * Sub + i];
                        if (float.IsNegativeInfinity(y)) continue;
                        lo = MathF.Min(lo, y); hi = MathF.Max(hi, y); c++;
                    }
                var k = cz * g.W + cx;
                g.N[k] = (byte)c;
                if (c > 0) { g.Min[k] = lo; g.Max[k] = hi; g.Known++; }
            }
        return g.Known > 0 ? g : null;
    }

    // a triangle counts when all of it is finite and it isn't upright (its normal's y a share of its length)
    private static bool Counts(float[] pos, uint ia, uint ib, uint ic)
    {
        float ax = pos[ia * 3], ay = pos[ia * 3 + 1], az = pos[ia * 3 + 2];
        float ux = pos[ib * 3] - ax, uy = pos[ib * 3 + 1] - ay, uz = pos[ib * 3 + 2] - az;
        float vx = pos[ic * 3] - ax, vy = pos[ic * 3 + 1] - ay, vz = pos[ic * 3 + 2] - az;
        float nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
        var l2 = nx * nx + ny * ny + nz * nz;
        if (!float.IsFinite(l2 + ax + ay + az) || !(l2 > 1e-18f)) return false;
        return ny * ny > UpMin * UpMin * l2;
    }

    /// <summary>The window round the cell (cx, cz): Window x Window pairs (lowest, highest), world cell (x, z) at
    /// [((z &amp; 255) * 256 + (x &amp; 255)) * 2]; a cell with no terrain is (Unknown, -Unknown). Returns the cells known.</summary>
    public static int Assemble(IEnumerable<Grid?> grids, int cx, int cz, float[] into, bool plateOnlyFloor = false)
    {
        const int n = Window;
        for (var i = 0; i < n * n; i++) { into[2 * i] = Unknown; into[2 * i + 1] = -Unknown; }
        int x0 = cx - n / 2, z0 = cz - n / 2;
        foreach (var g in grids)
        {
            if (g == null) continue;
            int ax0 = Math.Max(g.X0, x0), ax1 = Math.Min(g.X0 + g.W, x0 + n), az0 = Math.Max(g.Z0, z0), az1 = Math.Min(g.Z0 + g.H, z0 + n);
            for (var z = az0; z < az1; z++)
                for (var x = ax0; x < ax1; x++)
                {
                    var k = (z - g.Z0) * g.W + (x - g.X0);
                    // Visual triangles are not collision evidence. In plate-only mode a sliver
                    // must not become a whole floor; require most of this plate cell's samples.
                    if (g.N[k] < (plateOnlyFloor ? Sub * Sub / 2 + 1 : 1)) continue;
                    var j = ((z & (n - 1)) * n + (x & (n - 1))) * 2;
                    if (g.Min[k] < into[j]) into[j] = g.Min[k];
                    if (g.Max[k] > into[j + 1]) into[j + 1] = g.Max[k];
                }
        }
        var known = 0;
        for (var j = 0; j < 2 * n * n; j += 2)
        {
            if (into[j + 1] < into[j]) continue;
            if (plateOnlyFloor)
            {
                // Steep or overlapping plate ranges are ambiguous. Never send their
                // extrema as two floors; a consistent plate supplies one floor only.
                if (into[j + 1] - into[j] > MistFloorSelection.Like)
                { into[j] = Unknown; into[j + 1] = -Unknown; continue; }
                into[j + 1] = into[j];
            }
            known++;
        }
        return known;
    }

    /// <summary>The window's pair at a world point (false: no terrain there, or outside the window round (cx, cz)).</summary>
    public static bool At(float[] window, int cx, int cz, float x, float z, out float lo, out float hi)
    {
        const int n = Window;
        int ix = (int)MathF.Floor(x / Cell), iz = (int)MathF.Floor(z / Cell);
        lo = hi = 0f;
        if (ix < cx - n / 2 || ix >= cx + n / 2 || iz < cz - n / 2 || iz >= cz + n / 2) return false;
        var j = ((iz & (n - 1)) * n + (ix & (n - 1))) * 2;
        lo = window[j]; hi = window[j + 1];
        return hi >= lo;
    }
}
