// Lightwarden plugin 0.94.1 (add-on 0.99.1): the game's roof camera, as the add-on's snow uses it to keep out from under roofs.
// The game keeps a camera at EnvManager + 0x8E0 that looks along the fall of its rain and snow (straight down, slanted in a
// blizzard); each frame before its G-buffer pass it draws what's round the scene camera from there into a 256x256 "roof map" (the
// nearest thing's depth per texel), which its rain and snow particles test against (claude/roof-map-recon-2026-11-02). Its memory,
// from + 0x8F0, as 32 floats: a view (three rows of three, each padded to four: floats 0-2, 4-6, 8-10), its translation (12-14),
// then an orthographic projection (four rows of four: 16-31), row vectors (clip = [world, 1] V P).
// Rows() turns that into a world point's place in the map: u and v (0..1 across the map, v down as a texture's rows), depth (0..1
// along the fall), each as xyz per metre from the scene camera and w at the camera, since the map follows the camera and the add-on
// has the camera each frame was drawn with. Checked: everything finite, the view a rotation, the projection orthographic, the map
// 5-1000 m across and deep, the fall downward (at most about 78 degrees from straight down), the camera in or near the map.
namespace Lightwarden;

internal static class RoofCamera
{
    public const int EnvOffset = 0x8F0;
    public const int Floats = 32;

    public static bool Rows(ReadOnlySpan<float> f, System.Numerics.Vector3 cam, float[] rows)
    {
        if (f.Length < Floats || rows.Length < 12) return false;
        var m = new double[4, 4];   // [V 0; t 1]
        for (var r = 0; r < 3; r++) for (var c = 0; c < 3; c++) m[r, c] = f[4 * r + c];
        for (var c = 0; c < 3; c++) m[3, c] = f[12 + c];
        m[3, 3] = 1.0;
        var p = new double[4, 4];
        for (var r = 0; r < 4; r++) for (var c = 0; c < 4; c++) p[r, c] = f[16 + 4 * r + c];
        for (var r = 0; r < 4; r++) for (var c = 0; c < 4; c++) if (!double.IsFinite(m[r, c]) || !double.IsFinite(p[r, c])) return false;
        if (!float.IsFinite(cam.X) || !float.IsFinite(cam.Y) || !float.IsFinite(cam.Z)) return false;
        for (var a = 0; a < 3; a++)
            for (var b = 0; b < 3; b++)
                if (Math.Abs(m[a, 0] * m[b, 0] + m[a, 1] * m[b, 1] + m[a, 2] * m[b, 2] - (a == b ? 1.0 : 0.0)) > 0.02) return false;
        if (Math.Abs(p[0, 3]) > 1e-5 || Math.Abs(p[1, 3]) > 1e-5 || Math.Abs(p[2, 3]) > 1e-5 || Math.Abs(p[3, 3] - 1.0) > 1e-5) return false;
        var w = new double[4, 3];   // world -> clip x, y, z (clip w is 1)
        for (var r = 0; r < 4; r++)
            for (var c = 0; c < 3; c++)
            {
                var s = 0.0;
                for (var k = 0; k < 4; k++) s += m[r, k] * p[k, c];
                w[r, c] = s;
            }
        // u = 0.5 + 0.5 x, v = 0.5 - 0.5 y, depth = z
        double[] scale = { 0.5, -0.5, 1.0 }, bias = { 0.5, 0.5, 0.0 };
        var o = new float[12];
        for (var i = 0; i < 3; i++)
        {
            double gx = scale[i] * w[0, i], gy = scale[i] * w[1, i], gz = scale[i] * w[2, i];
            var at = bias[i] + scale[i] * (cam.X * w[0, i] + cam.Y * w[1, i] + cam.Z * w[2, i] + w[3, i]);
            var len = Math.Sqrt(gx * gx + gy * gy + gz * gz);
            if (!(len >= 1.0 / 1000.0 && len <= 1.0 / 5.0) || !double.IsFinite(at) || at < -0.5 || at > 1.5) return false;
            if (i == 2 && !(-gy / len >= 0.2)) return false;
            o[4 * i] = (float)gx; o[4 * i + 1] = (float)gy; o[4 * i + 2] = (float)gz; o[4 * i + 3] = (float)at;
        }
        Array.Copy(o, rows, 12);
        return true;
    }
}
