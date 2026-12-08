using System;
using System.Collections.Generic;

namespace Lightwarden;

// (plugin 1.23) The game-memory self-test's core: patterns found in the game's code at load, with no Dalamud dependency (the offline
// test harness compiles this file as it is). A probe is a pattern of the game's own code (wildcards where a patch moves addresses):
// - Code: where a function or an instruction is (the address = the match + Offset);
// - Call: a call's target (the rel32 at the match + Offset);
// - Rip: a rip-relative operand's target, a global (its disp32 at the match + Offset + DispAt, the instruction ending at + InsnEnd);
// - Witness: game code that uses a structure offset the plugin relies on, with the offset written out (not a wildcard). If a patch
//   moves that field, every instruction using it changes, so the witness stops matching and the features needing it turn off.
// A probe is found when one of its patterns matches exactly once in the game's .text; on the verified build each pattern is first
// tried where it was when the table was made (no search). SameAs: two probes that must resolve to the same address (a hook's call
// site and the function it reaches), or this one counts as missing.
internal enum ProbeKind { Code, Call, Rip, Witness }

/// <summary>A feature of the table: its label and what it does for the Diagnostics list; CsOnly: it uses only ClientStructs (which
/// follows each patch by itself), so no probe of the game's code decides it.</summary>
internal sealed record GameFeatureInfo(GameFeature Feature, string Label, string What, bool CsOnly, string[] Deps);

internal sealed class Probe
{
    public required string Id;
    public required ProbeKind Kind;
    public required string[] Patterns;
    public int Offset;            // Code / Call / Rip: from the match to the instruction (or the function start)
    public int DispAt = 3;        // Rip: the disp32's place in the instruction
    public int InsnEnd = 7;       // Rip: the instruction's length
    public required int[] VerifiedAt;   // per pattern: where it matched (its start, an RVA) on the verified build
    public required int VerifiedRva;    // Code / Call / Rip: the resolved address on the verified build; Witness: 0
    public required ulong Features;     // GameFeature bits that need it
    public required string What;        // for the Diagnostics list
    public string? SameAs;              // another probe that must resolve to the same address

    // results
    public bool Found;
    public int Rva = -1;          // resolved (Code / Call / Rip)
    public int MatchAt = -1;      // where the pattern that matched starts
    public int PatternUsed = -1;
    public string Status = "not checked";
}

internal static class ProbePattern
{
    internal readonly struct Parsed
    {
        public readonly byte[] Bytes; public readonly bool[] Fixed; public readonly int AnchorAt, AnchorLen;
        public Parsed(byte[] b, bool[] f, int at, int len) { Bytes = b; Fixed = f; AnchorAt = at; AnchorLen = len; }
    }

    public static Parsed Parse(string pattern)
    {
        var parts = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var b = new byte[parts.Length]; var f = new bool[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i] == "??" || parts[i] == "?") continue;
            b[i] = Convert.ToByte(parts[i], 16); f[i] = true;
        }
        // the longest run of fixed bytes is searched first (vectorised IndexOf), the rest checked at each hit
        int bestAt = 0, bestLen = 0;
        for (var i = 0; i < f.Length;)
        {
            if (!f[i]) { i++; continue; }
            var j = i; while (j < f.Length && f[j]) j++;
            if (j - i > bestLen) { bestAt = i; bestLen = j - i; }
            i = j;
        }
        if (bestLen == 0) throw new ArgumentException("a probe pattern needs fixed bytes");
        return new Parsed(b, f, bestAt, bestLen);
    }

    public static bool MatchesAt(ReadOnlySpan<byte> text, int at, in Parsed p)
    {
        if (at < 0 || at + p.Bytes.Length > text.Length) return false;
        for (var i = 0; i < p.Bytes.Length; i++)
            if (p.Fixed[i] && text[at + i] != p.Bytes[i]) return false;
        return true;
    }

    /// <summary>Matches in text, up to max; the first one's index in first.</summary>
    public static int Count(ReadOnlySpan<byte> text, in Parsed p, int max, out int first)
    {
        first = -1; var n = 0;
        var anchor = new ReadOnlySpan<byte>(p.Bytes, p.AnchorAt, p.AnchorLen);
        var from = p.AnchorAt;
        while (from < text.Length)
        {
            var k = text[from..].IndexOf(anchor);
            if (k < 0) break;
            var hit = from + k;
            var start = hit - p.AnchorAt;
            if (MatchesAt(text, start, p))
            {
                if (n == 0) first = start;
                if (++n >= max) break;
            }
            from = hit + 1;
        }
        return n;
    }
}

internal sealed class ProbeTable
{
    public readonly List<Probe> Probes;
    public ProbeTable(List<Probe> probes) { Probes = probes; }

    /// <summary>text: the game's .text as loaded (an unhooked copy), textRva: its RVA. verifiedBuild: the exe's hash is the one the
    /// table was made for (each pattern is tried at its recorded place first).</summary>
    public void Resolve(ReadOnlySpan<byte> text, int textRva, bool verifiedBuild)
    {
        foreach (var p in Probes) ResolveOne(text, textRva, verifiedBuild, p);
        foreach (var p in Probes)
        {
            if (p.SameAs == null || !p.Found) continue;
            var other = Get(p.SameAs);
            if (other == null) { p.Found = false; p.Status = $"missing: {p.SameAs} isn't in the table"; continue; }
            if (other.Found && other.Rva != p.Rva)
            {
                p.Found = false;
                p.Status = $"missing: found at 0x{p.Rva:X}, but {p.SameAs} leads to 0x{other.Rva:X}";
            }
        }
    }

    private static void ResolveOne(ReadOnlySpan<byte> text, int textRva, bool verifiedBuild, Probe p)
    {
        p.Found = false; p.Rva = -1; p.MatchAt = -1; p.PatternUsed = -1;
        try
        {
            var notes = new List<string>();
            for (var k = 0; k < p.Patterns.Length && !p.Found; k++)
            {
                var parsed = ProbePattern.Parse(p.Patterns[k]);
                var at = -1;
                if (verifiedBuild && k < p.VerifiedAt.Length && ProbePattern.MatchesAt(text, p.VerifiedAt[k] - textRva, parsed))
                    at = p.VerifiedAt[k] - textRva;   // where it was when the table was made (checked offline to be its only match)
                else
                {
                    var n = ProbePattern.Count(text, parsed, 2, out var first);
                    if (n == 1) at = first;
                    else notes.Add(n == 0 ? $"pattern {k + 1}: no match" : $"pattern {k + 1}: more than one match");
                }
                if (at < 0) continue;
                var rva = -1;
                switch (p.Kind)
                {
                    case ProbeKind.Code: rva = textRva + at + p.Offset; break;
                    case ProbeKind.Call:
                    {
                        var c = at + p.Offset;
                        if (c < 0 || c + 5 > text.Length || text[c] != 0xE8) { notes.Add($"pattern {k + 1}: no call there"); continue; }
                        rva = textRva + c + 5 + BitConverter.ToInt32(text.Slice(c + 1, 4));
                        break;
                    }
                    case ProbeKind.Rip:
                    {
                        var c = at + p.Offset;
                        if (c < 0 || c + p.InsnEnd > text.Length) { notes.Add($"pattern {k + 1}: out of range"); continue; }
                        rva = textRva + c + p.InsnEnd + BitConverter.ToInt32(text.Slice(c + p.DispAt, 4));
                        break;
                    }
                }
                p.Found = true; p.Rva = rva; p.MatchAt = textRva + at; p.PatternUsed = k;
            }
            if (p.Found)
                p.Status = p.Kind == ProbeKind.Witness
                    ? (p.MatchAt == p.VerifiedAt[Math.Min(p.PatternUsed, p.VerifiedAt.Length - 1)]
                        ? $"found (pattern {p.PatternUsed + 1}), where it was in the verified build"
                        : $"found (pattern {p.PatternUsed + 1}) at 0x{p.MatchAt:X} (0x{p.VerifiedAt[Math.Min(p.PatternUsed, p.VerifiedAt.Length - 1)]:X} in the verified build)")
                    : (p.Rva == p.VerifiedRva ? $"found at 0x{p.Rva:X}, as in the verified build" : $"found at 0x{p.Rva:X} (0x{p.VerifiedRva:X} in the verified build)");
            else p.Status = "missing: " + string.Join("; ", notes);
        }
        catch (Exception ex) { p.Found = false; p.Status = "error: " + ex.Message; }
    }

    /// <summary>Every probe the feature needs is found (true for a feature that needs none: ClientStructs only).</summary>
    public bool Ok(ulong feature)
    {
        foreach (var p in Probes)
            if ((p.Features & feature) != 0 && !p.Found) return false;
        return true;
    }

    public int Count(ulong feature, bool foundOnly)
    {
        var n = 0;
        foreach (var p in Probes)
            if ((p.Features & feature) != 0 && (!foundOnly || p.Found)) n++;
        return n;
    }

    public Probe? Get(string id) { foreach (var p in Probes) if (p.Id == id) return p; return null; }

    /// <summary>The resolved RVA of a Code / Call / Rip probe, -1 if it isn't found.</summary>
    public int Rva(string id) { var p = Get(id); return p != null && p.Found ? p.Rva : -1; }
}
