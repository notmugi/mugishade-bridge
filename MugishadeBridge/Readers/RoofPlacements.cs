using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Lumina;

namespace Lightwarden;

// Read only ordinary, visible map models. Never infer an event, housing, festival or layer-set state
// from the currently visible territory. Use Lumina for SqPack IO and read the small required subset
// of FileFormat.cs (FFXIVClientStructs) directly: Lumina BGInstanceObject.IsVisible is eight bytes
// early in current archives (two extra material words), and SgbFile doesn't decode the action folder.
internal static class RoofPlacements
{
    private readonly record struct Part(string Path, Matrix4x4 Local, bool Group);

    public static List<(string Path, Matrix4x4 World)> Read(GameData data, string bg, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = new List<(string Path, Matrix4x4 World)>();
        if (string.IsNullOrWhiteSpace(bg) || !bg.Contains("/level/", StringComparison.OrdinalIgnoreCase)) return result;
        if (!bg.StartsWith("bg/", StringComparison.OrdinalIgnoreCase)) bg = "bg/" + bg;
        var scene = data.GetFile(bg.EndsWith(".lvb", StringComparison.OrdinalIgnoreCase) ? bg : bg + ".lvb");
        if (scene == null) return result;
        var map = new Layout(scene.Data);
        if (!map.Header("LVB1"u8, "SCN1"u8)) return result;
        // Use the selected LVB's own resource list: another LVB in the same directory needn't use bg.lgb.
        int paths = map.Relative(Scene, 0x14);
        var cache = new Dictionary<string, List<Part>>(StringComparer.OrdinalIgnoreCase);
        var stack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int visits = 0;
        foreach (int entry in map.Array(paths, map.Int(Scene + 0x18), 4))
        {
            token.ThrowIfCancellationRequested();
            string path = map.Path(paths, entry - paths);
            if (!path.EndsWith("/bg.lgb", StringComparison.OrdinalIgnoreCase)) continue;
            var file = data.GetFile(path);
            if (file == null) continue;
            var lgb = new Layout(file.Data);
            if (lgb.Header("LGB1"u8, "LGP1"u8)) Expand(lgb.Group(Scene, token), Matrix4x4.Identity);
        }
        return result;

        void Expand(List<Part> parts, Matrix4x4 parent)
        {
            foreach (var part in parts)
            {
                token.ThrowIfCancellationRequested();
                if (++visits > 500_000) throw new InvalidDataException("Placement expansion limit exceeded");
                var world = part.Local * parent; // System.Numerics uses row vectors; child first.
                if (!float.IsFinite(world.GetDeterminant()) || !Finite(world.Translation)) continue;
                if (!part.Group) { result.Add((part.Path, world)); continue; }
                if (stack.Count >= 8 || !stack.Add(part.Path)) continue;
                if (!cache.TryGetValue(part.Path, out var nested))
                {
                    if (cache.Count >= 8192) throw new InvalidDataException("Shared group limit exceeded");
                    var sgb = data.GetFile(part.Path);
                    nested = [];
                    if (sgb != null)
                    {
                        try { nested = new Layout(sgb.Data).StaticSharedGroup(token); }
                        catch (InvalidDataException) { /* Unsupported group; retain the rest of the map. */ }
                    }
                    cache.Add(part.Path, nested);
                }
                Expand(nested, world);
                stack.Remove(part.Path);
            }
        }
    }

    // Scene payload begins after the file and first chunk headers. All offsets below are relative,
    // sometimes to a record, sometimes to the *start* of an offset array (not its current entry).
    private const int Scene = 0x14;
    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    private sealed class Layout(byte[] buf)
    {
        public bool Header(ReadOnlySpan<byte> file, ReadOnlySpan<byte> chunk) => buf.Length >= Scene &&
            buf.AsSpan(0, 4).SequenceEqual(file) && Int(8) == 1 && buf.AsSpan(12, 4).SequenceEqual(chunk);
        private void Check(int p, int n)
        {
            if (p < 0 || n < 0 || p > buf.Length - n) throw new InvalidDataException("Bad layout range");
        }
        public int Int(int p) { Check(p, 4); return BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(p)); }
        public int Relative(int origin, int field)
        {
            int off = Int(origin + field);
            if (off < 0 || off > buf.Length - origin) throw new InvalidDataException("Bad layout offset");
            return origin + off;
        }
        public IEnumerable<int> Array(int p, int count, int stride)
        {
            if (count < 0 || count > 500_000) throw new InvalidDataException("Bad layout count");
            Check(p, count * stride);
            for (int i = 0; i < count; ++i) yield return p + i * stride;
        }
        public string Path(int origin, int field)
        {
            int p = Relative(origin, field);
            int end = System.Array.IndexOf(buf, (byte)0, p, Math.Min(buf.Length - p, 512));
            return end > p ? Encoding.UTF8.GetString(buf, p, end - p) : "";
        }
        private Vector3 Vec(int p) => new(BitConverter.Int32BitsToSingle(Int(p)),
            BitConverter.Int32BitsToSingle(Int(p + 4)), BitConverter.Int32BitsToSingle(Int(p + 8)));

        public List<Part> StaticSharedGroup(CancellationToken token)
        {
            if (!Header("SGB1"u8, "SCN1"u8) || Int(Scene + 4) != 1 || Int(Scene + 0x18) != 0 ||
                Int(Scene + 0x1c) != 0 || Int(Scene + 0x24) != 0 || Int(Scene + 0x28) != 0 ||
                Int(Scene + 0x2c) != 0 || Int(Scene + 0x30) != 0) return [];
            // Single embedded group only, no housing settings, external layers, timelines or SG actions
            // (doors, rotations, transforms...). Their model-space pose isn't necessarily the placed pose.
            if (Int(Scene + 0x10) == 0 || Int(Relative(Scene, 0x10) + 4) != 0 || Int(Scene + 0x20) == 0) return [];
            int settings = Relative(Scene, 0x20);
            if (Int(settings + 0x20) == 0 || Int(Relative(settings, 0x20) + 4) != 0) return [];
            return Group(Relative(Scene, 0), token);
        }

        public List<Part> Group(int group, CancellationToken token)
        {
            var parts = new List<Part>();
            int table = Relative(group, 8);
            foreach (int le in Array(table, Int(group + 12), 4))
            {
                token.ThrowIfCancellationRequested();
                int l = Relative(table, le - table);
                if (Int(l + 0x18) != 0 || Int(l + 0x1c) != 0 || Int(l + 0x20) != 0 ||
                    Int(l + 0x14) == 0) continue;
                int filter = Relative(l, 0x14);
                if (Int(filter) != 0 || Int(filter + 8) != 0) continue;
                // Don't publish geometry for instances referenced by an object-behaviour set.
                var controlled = new HashSet<(int Type, int Id)>();
                for (int col = 0x24; col <= 0x2c; col += 8)
                    foreach (int b in Array(Relative(l, col), Int(l + col + 4), 12))
                        controlled.Add((Int(b), Int(b + 4)));
                int objs = Relative(l, 8);
                foreach (int oe in Array(objs, Int(l + 12), 4))
                {
                    token.ThrowIfCancellationRequested();
                    int i = Relative(objs, oe - objs), type = Int(i);
                    if (type is not (1 or 6) || controlled.Contains((type, Int(i + 4)))) continue;
                    if (type == 1) { Check(i, 0x51); if (buf[i + 0x50] != 1) continue; }
                    else if (Int(i + 0x3c) != 0 || Int(i + 0x48) != 0) continue; // overrides or moving on a path
                    string path = Path(i, 0x30);
                    if (!(path.StartsWith("bg/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("bgcommon/", StringComparison.OrdinalIgnoreCase)) ||
                        !path.EndsWith(type == 1 ? ".mdl" : ".sgb", StringComparison.OrdinalIgnoreCase)) continue;
                    var t = Vec(i + 12); var r = Vec(i + 24); var s = Vec(i + 36);
                    if (!Finite(t) || !Finite(r) || !Finite(s) || s.X == 0 || s.Y == 0 || s.Z == 0) continue;
                    // File angles are radians (e.g. 2.3561945 = 135 degrees in s1t2/level/bg.lgb).
                    // Same XYZ application order as SaintCoinach's map viewer / FFXIVCS qZ*qY*qX.
                    var m = Matrix4x4.CreateScale(s) * Matrix4x4.CreateRotationX(r.X) *
                        Matrix4x4.CreateRotationY(r.Y) * Matrix4x4.CreateRotationZ(r.Z) * Matrix4x4.CreateTranslation(t);
                    parts.Add(new(path, m, type == 6));
                }
            }
            return parts;
        }
    }
}
