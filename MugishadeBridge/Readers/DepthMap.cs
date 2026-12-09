using System.Numerics;

namespace Lightwarden;

/// <summary>
/// (plugin 0.99.1, add-on 0.99.9) The add-on's depth map of a frame (dmap.hpp, read through DepthBridge): W x H tiles across the
/// screen, each one's nearest and farthest surface in metres along the view (0 0: nothing drawn, the sky), with the camera the
/// depth was made from (a few frames before it's read). No game types: the autofocus director uses it.
/// </summary>
internal sealed class DepthMap
{
    public int W, H;                 // tiles
    public uint Number;              // the add-on's count of maps (a new map when it changes)
    public int ScreenW, ScreenH;     // the depth's size (px)
    public int Age;                  // frames from its making to its reading (the add-on's count)
    public Vector3 CamPos, Right, Up, Fwd;   // the camera it was made from (world; unit axes)
    public float TanX, TanY;         // the half field of view's tangents
    public float[] Min = Array.Empty<float>(), Max = Array.Empty<float>();   // row by row from the top

    public void Resize(int w, int h)
    {
        if (Min.Length != w * h) { Min = new float[w * h]; Max = new float[w * h]; }
        W = w; H = h;
    }

    /// <summary>The camera from the game's constants' rows 3-5 (view -> world: x right, y up, z backward; w the position).</summary>
    public void SetCamera(ReadOnlySpan<float> rows, float tanX, float tanY)
    {
        CamPos = new Vector3(rows[3], rows[7], rows[11]);
        Right = Unit(new Vector3(rows[0], rows[4], rows[8]));
        Up = Unit(new Vector3(rows[1], rows[5], rows[9]));
        Fwd = Unit(-new Vector3(rows[2], rows[6], rows[10]));
        TanX = tanX; TanY = tanY;
    }

    private static Vector3 Unit(Vector3 v) => v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : Vector3.Zero;

    /// <summary>Made from (about) this camera: within 0.5 m, 5 degrees and 5 % of its field of view.</summary>
    public bool Matches(Vector3 camPos, Vector3 fwd, float tanY)
        => W > 0 && H > 0 && Min.Length == W * H && TanX > 0f && TanY > 0f && Vector3.Distance(camPos, CamPos) < 0.5f
           && Vector3.Dot(fwd, Fwd) > 0.9962f && MathF.Abs(TanY - tanY) <= 0.05f * tanY;

    /// <summary>A world point's tile, and its depth along the map's view; false when behind the camera or outside the frame.</summary>
    public bool Tile(Vector3 p, out int index, out float z)
    {
        index = -1;
        var v = p - CamPos;
        z = Vector3.Dot(v, Fwd);
        if (!(z > 0.05f) || W <= 0 || H <= 0) return false;
        var x = Vector3.Dot(v, Right) / (z * TanX);
        var y = Vector3.Dot(v, Up) / (z * TanY);
        if (!(MathF.Abs(x) < 1f && MathF.Abs(y) < 1f)) return false;
        var tx = Math.Clamp((int)((x + 1f) * 0.5f * W), 0, W - 1);
        var ty = Math.Clamp((int)((1f - y) * 0.5f * H), 0, H - 1);
        index = ty * W + tx;
        return true;
    }

    /// <summary>A tile's centre on the screen (-1..1 across, -1..1 up).</summary>
    public Vector2 Ndc(int index) => new((index % W + 0.5f) / W * 2f - 1f, 1f - (index / W + 0.5f) / H * 2f);

    public void CopyFrom(DepthMap o)
    {
        Resize(o.W, o.H);
        Number = o.Number; ScreenW = o.ScreenW; ScreenH = o.ScreenH; Age = o.Age;
        CamPos = o.CamPos; Right = o.Right; Up = o.Up; Fwd = o.Fwd; TanX = o.TanX; TanY = o.TanY;
        Array.Copy(o.Min, Min, Min.Length); Array.Copy(o.Max, Max, Max.Length);
    }

    // ---- the packed form (v4): each tile's depth as 16 bits, 0 for nothing drawn, else 1 + log2(z / 5 cm) x 256 (a 256th of
    // a stop: within 0.14 %); a map is its tiles' nearest surfaces, then their farthest, each less the clip's map before it (none: as
    // they are), the differences' high bytes, then their low ones, deflated, in base 64
    public const float QBase = 0.05f, QSteps = 256f;





}
