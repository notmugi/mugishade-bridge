using System.Numerics;
namespace MugishadeBridge;

// Keep the two records inside their existing, separate writer sequences in Plugin.Frame.
internal static class SpeakerFocus
{
    public static uint Mode(bool gpose, bool watching, bool watching78, bool occupied) => gpose ? 2u : watching || watching78 || occupied ? 1u : 0u;
    public static bool Valid(Vector2 uv, float z) => uv.X is >= 0 and <= 1 && uv.Y is >= 0 and <= 1 && z is > .05f and <= 10000f;
    public static void WriteSpeaker(Section s, bool found, Vector2 uv, float depth)
    {
        s.U(76, found ? 1u : 0u); s.F(80, uv.X); s.F(84, uv.Y); s.F(92, depth);
    }
    public static void WriteAF(Section s, bool found, bool cut, Vector2 uv, float depth, float fNumber, uint shot)
    {
        const int b = 256;
        s.U(b+3692, found ? (cut ? 3u : 1u) : 0u); s.F(b+3696, depth);
        s.F(b+3700, found ? (fNumber is >= .7f and <= 64f ? fNumber : 2.8f) : 0f);
        s.F(b+3704, uv.X); s.F(b+3708, uv.Y); s.U(b+3712, found ? shot : 0);
    }
}
