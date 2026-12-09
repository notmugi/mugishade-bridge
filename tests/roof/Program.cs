using System.Globalization;
using System.Numerics;
using Lightwarden;
using Lumina;
using Lumina.Excel.Sheets;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 1 || !Directory.Exists(Path.Combine(args[0], "ffxiv"))) {
    Console.Error.WriteLine("Usage: dotnet run --project tests/roof/check.csproj -- /path/to/game/sqpack");
    return 2;
}
using var data = new GameData(args[0]);
var token = CancellationToken.None;
var errors = new List<string>();
var territories = data.GetExcelSheet<TerritoryType>();
var levels = data.GetExcelSheet<Level>();

foreach (var (id, expectedBg, probes) in new (uint, string, Probe[])[] {
    (130, "ffxiv/wil_w1/twn/w1t1/level/w1t1", [new(3146810, "Quicksand / Momodi", true), new(4101490, "Hall of Flames / Swift", true), new(10416797, "Street near Emerald Avenue", false)]),
    (131, "ffxiv/wil_w1/twn/w1t2/level/w1t2", [new(2617212, "Gladiators' Guild / Mylla", true), new(3969289, "Sapphire Avenue Exchange / Seseroga", false)])
}) {
    string bg = territories.GetRow(id).Bg.ToString();
    Console.WriteLine($"\n{id}: {bg}");
    if (bg != expectedBg) { errors.Add($"{id}: expected BG {expectedBg}"); continue; }
    List<(string Path, Matrix4x4 World)> placements = RoofPlacements.Read(data, bg, token);
    if (placements.Count == 0) { errors.Add($"{id}: no placements"); continue; }
    Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
    foreach (var (path, world) in placements) {
        if (string.IsNullOrWhiteSpace(path) || !Finite(world)) throw new InvalidDataException($"{id}: invalid placement '{path}'");
        min = Vector3.Min(min, world.Translation); max = Vector3.Max(max, world.Translation);
    }
    Console.WriteLine($"{placements.Count} instances, {placements.Select(p => p.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()} distinct paths; translation bounds (XYZ m) {min:F1} .. {max:F1}");
    foreach (var probe in probes) {
        var level = levels.GetRow(probe.Row);
        if (level.Territory.RowId != id) { errors.Add($"{id}: Level {probe.Row} moved territory"); continue; }
        int cx = (int)MathF.Floor(level.X / 4), cz = (int)MathF.Floor(level.Z / 4);
        // Production builds in world metres, rounded to the centre of the current 8-cell tile.
        var field = PlacedRoofField.Build(data, placements, (cx >> 3)*32 + 16, (cz >> 3)*32 + 16, token);
        if (field == null) { errors.Add($"{id} {probe.Name}: no field"); continue; }
        int votes = field.Votes(cx, cz, level.Y), above = field.Votes(cx, cz, 1000f);
        // A fixed plane around each landmark: distribution is diagnostic, NOT a reconstructed street map.
        int[] histogram = new int[6];
        for (int z = cz-8; z <= cz+8; z++) for (int x = cx-8; x <= cx+8; x++) {
            int v = field.Votes(x, z, level.Y);
            if ((uint)v > 5) throw new InvalidDataException($"{id}: votes({x},{z},{level.Y})={v} out of 0..5");
            histogram[v]++;
        }
        Console.WriteLine($"  {probe.Name}, Level {probe.Row}: world ({level.X:F1},{level.Y:F1},{level.Z:F1}), cell ({cx},{cz}): {votes}/5 votes; at y=1000: {above}/5; 17x17 histogram [0..5]: {string.Join(',',histogram)}");
        if (above != 0 || (probe.Covered ? votes < 3 : votes != 0))
            errors.Add($"{id} {probe.Name}: expected {(probe.Covered ? "majority cover" : "open")} at landmark and open above city");
    }
}
foreach (var error in errors) Console.Error.WriteLine("FAIL: " + error);
if (errors.Count != 0) return 1;
Console.WriteLine("Roof verification passed.");
return 0;

static bool Finite(Matrix4x4 m) => float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14)
    && float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24)
    && float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34)
    && float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);
record Probe(uint Row, string Name, bool Covered);
