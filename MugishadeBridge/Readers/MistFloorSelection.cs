namespace Lightwarden;

// The five existing column probes, centre first. NaN means no candidate at that probe.
internal static class MistFloorSelection
{
    public const float Like = 2.5f, Gap = 1.5f;

    // With no centre support, require three of all five probes in one height band.
    // Pick the tightest band on equal support, then a measured median (never the minimum).
    private static float Majority(Span<float> heights)
    {
        int n = 0;
        for (int i = 0; i < heights.Length; ++i)
            if (float.IsFinite(heights[i])) heights[n++] = heights[i];
        heights[..n].Sort();
        int best = 2;
        float width = float.PositiveInfinity, representative = float.NaN;
        for (int i = 0; i + 2 < n; ++i)
        {
            int end = i + 1;
            while (end < n && heights[end] - heights[i] <= Like) ++end;
            int count = end - i;
            float span = heights[end - 1] - heights[i];
            if (count >= 3 && (count > best || (count == best && span < width)))
            {
                best = count; width = span; representative = heights[i + count / 2];
            }
        }
        return representative;
    }

    // One vote per column, attached to a measured floor in that same column.
    // Unknown samples do not imply a roof. Fixed denominator feathers the silhouette.
    public static byte RoofVotes(float anchor, ReadOnlySpan<float> lo, ReadOnlySpan<float> top,
        ReadOnlySpan<bool> lowCovered, ReadOnlySpan<bool> topCovered) {
        int n=0;
        for(int i=0;i<lo.Length;i++) {
            float dl=MathF.Abs(lo[i]-anchor), dt=MathF.Abs(top[i]-anchor);
            bool upper=dt<dl;
            if ((upper?dt:dl)<Gap && (upper?topCovered[i]:lowCovered[i])) n++;
        }
        return (byte)n;
    }

    // Buffers are scratch space; upper contains only tops observed above a separate lower hit.
    public static byte Select(Span<float> lows, Span<float> upper, out float lo, out float hi)
    {
        lo = float.IsFinite(lows[0]) ? lows[0] : Majority(lows);
        hi = lo;
        if (!float.IsFinite(lo)) return 1;
        float top = Majority(upper);
        if (!(top - lo >= Gap)) return 2;
        hi = top;
        return 3;
    }
}
