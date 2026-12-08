using System;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Lightwarden;

// (plugin 1.23) A ClientStructs check: the plugin reads or writes a game structure at a fixed offset that ClientStructs names too.
// Dalamud ships ClientStructs updated for each patch (it doesn't load on a new game version until it is), so if ClientStructs now
// puts that field somewhere else, the game moved it: the features using the plugin's offset turn off. A field ClientStructs no
// longer has (renamed) can't be checked and doesn't turn anything off; the witnesses still guard it. A type ClientStructs no longer
// has fails its checks (the plugin's own code using it would fail too): the type comes through a lambda, so only that check sees
// the TypeLoadException (review must-fix 2). No Dalamud types here: the offline harness compiles this file too.
internal sealed class CsCheck
{
    public required string Id;
    public required string TypeName;
    public required Func<Type> TypeOf;
    public required string Field;   // "" = the struct's size
    public required int Offset;
    public required ulong Features;
    public bool Ok = true;
    public bool Checked;
    public string Status = "not checked";

    public void Evaluate()
    {
        Checked = false;
        Ok = true;
        Type Type;
        try { Type = TypeOf(); }
        catch (Exception ex)
        {
            Ok = false;
            Status = $"ClientStructs has no {TypeName} now (renamed or removed: {ex.GetType().Name}); the features using it are off";
            return;
        }
        try
        {
            int have;
            if (Field.Length == 0)
            {
                var size = Type.StructLayoutAttribute?.Size ?? 0;
                if (size <= 0) { Status = $"can't check: ClientStructs gives no size for {Type.Name}"; return; }
                have = size;
            }
            else
            {
                var f = Type.GetField(Field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f == null) { Status = $"can't check: ClientStructs has no {Type.Name}.{Field} now"; return; }
                var a = f.GetCustomAttribute<FieldOffsetAttribute>();
                if (a == null) { Status = $"can't check: {Type.Name}.{Field} has no fixed offset"; return; }
                have = a.Value;
            }
            Checked = true;
            Ok = have == Offset;
            Status = Ok ? $"agrees (0x{Offset:X})" : $"ClientStructs now has 0x{have:X}, Lightwarden 0x{Offset:X}";
        }
        catch (Exception ex) { Ok = true; Checked = false; Status = "can't check: " + ex.Message; }
    }

    private string ShortType => TypeName[(TypeName.LastIndexOf('.') + 1)..];
    public string Name => Field.Length == 0 ? $"size of {ShortType}" : $"{ShortType}.{Field}";
}

/// <summary>(plugin 1.23) ClientStructs' own resolved address for what a code probe finds (Dalamud resolves ClientStructs' signatures at
/// its start): if it's resolved and differs from the probe's, one of the two matched the wrong code and the probe counts as
/// missing.</summary>
internal sealed class AddressCheck
{
    public required string Probe;
    public required string Name;
    public required Func<nint> Get;
    public string Status = "not checked";
}
