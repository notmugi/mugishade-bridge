using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Component.GUI;
using CharacterBase = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase;
using SceneObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;

namespace Lightwarden;

// (plugin 0.82) What the autofocus sees each frame in a cutscene, read once for the director: the 16 nearest
// drawn characters (name, kind, head, eyes, facing from EyeFinder) and the dialogue line (AddonTalk's text, a new entry only
// when it changes). Names and lines are kept in tables (indexes in FocusChar.Name and Text); the speaker's name goes into the
// same table so an index comparison tells who's speaking.
// (plugin 0.99) Also each character's object index (the director's tracks follow it through a cutscene) and, from EyeFinder, the
// hands and head in the body's own frame and the pelvis (for "focus on whoever acts"; FocusChar.Flags bit 2 when read).
internal sealed unsafe class FocusScene
{
    public const int MaxChars = 16;
    private const float MaxDistance = 60f;

    public readonly FocusChar[] Chars = new FocusChar[MaxChars];
    public int Count { get; private set; }
    public int Text { get; private set; } = -1;   // the dialogue line now (texts index), -1 none
    public int Speaker { get; private set; } = -1; // the dialogue box's name (names index), -1 none
    public readonly List<string> Names = new(), Texts = new();

    private readonly Dictionary<ulong, int> nameIndex = new(), textIndex = new();
    private readonly EyeFinder eyes = new();
    /// <summary>(plugin 1.23) The game-memory self-test vouches for the characters' raw offsets (the race byte, the skeleton the eyes
    /// come from); without it the scene has names, places and heights only.</summary>
    public bool Raw = true;
    private readonly List<(nint Go, float D)> near = new();
    private ulong lastTextHash;

    public FocusScene() => Intern("");   // index 0: unnamed (FocusDirector.EmptyName)

    public void Clear() { Count = 0; Text = -1; Speaker = -1; lastTextHash = 0; }

    public void Update(Vector3 cam, string speakerName, Dalamud.Plugin.Services.IGameGui gui)
    {
        Speaker = speakerName.Length > 0 ? Intern(speakerName) : -1;
        Text = ReadLine(gui);
        Count = Characters(cam);
    }

    private int ReadLine(Dalamud.Plugin.Services.IGameGui gui)
    {
        var addon = (nint)gui.GetAddonByName("Talk").Address;
        if (addon == 0) { lastTextHash = 0; return -1; }
        var unit = (AtkUnitBase*)addon;
        if (!unit->IsVisible && !gui.GameUiHidden) { lastTextHash = 0; return -1; }
        var node = ((FFXIVClientStructs.FFXIV.Client.UI.AddonTalk*)addon)->AtkTextNode228;
        if (node == null) return -1;
        var raw = node->NodeText.AsSpan();
        var h = Hash(raw);
        if (h == lastTextHash) return Text;
        lastTextHash = h;
        if (raw.Length == 0) return -1;
        if (!textIndex.TryGetValue(h, out var i))
        {
            i = Texts.Count;
            Texts.Add(node->NodeText.ToString());
            textIndex[h] = i;
        }
        return i;
    }

    private int Characters(Vector3 cam)
    {
        near.Clear();
        var mgr = GameObjectManager.Instance();
        if (mgr == null) return 0;
        var objects = mgr->Objects.IndexSorted;
        for (var i = 0; i < objects.Length; i++)
        {
            var go = objects[i].Value;
            if (go == null || go->DrawObject == null) continue;
            if (((int)go->RenderFlags & (int)VisibilityFlags.Model) != 0) continue;
            if (go->DrawObject->Object.GetObjectType() != SceneObjectType.CharacterBase) continue;
            var d = Vector3.Distance(go->DrawObject->Object.Position, cam);
            if (d < MaxDistance) near.Add(((nint)go, d));
        }
        near.Sort((a, b) => a.D.CompareTo(b.D));
        var n = 0;
        foreach (var (p, _) in near)
        {
            if (n >= MaxChars) break;
            var go = (GameObject*)p;
            var chara = (CharacterBase*)go->DrawObject;
            ref var c = ref Chars[n];
            c = default;
            var nm = go->GetName();
            var raw = nm.HasValue ? nm.AsSpan() : ReadOnlySpan<byte>.Empty;
            var h = Hash(raw);
            if (!nameIndex.TryGetValue(h, out c.Name))
            {
                c.Name = Names.Count;
                Names.Add(System.Text.Encoding.UTF8.GetString(raw));
                nameIndex[h] = c.Name;
            }
            c.Kind = (byte)go->ObjectKind;
            c.Race = Raw && chara->GetModelType() == CharacterBase.ModelType.Human ? *(byte*)((nint)chara + 0xA20) : (byte)0;
            if ((go->DrawObject->Flags & 0x09) == 0x09) c.Flags |= 1;   // the draw object's visible flags (ClientStructs' IsVisible)
            var height = go->GetHeight();
            if (!float.IsFinite(height) || height <= 0.05f) height = go->Height;
            c.Height = float.IsFinite(height) ? height : 0f;
            c.Root = chara->DrawObject.Object.Position;
            c.Id = go->ObjectIndex + 1;   // (0.99) stable through a cutscene: the director's tracks follow it
            if (Raw && eyes.TryFind(chara, cam, out var r))
            {
                c.Source = (byte)r.Source; c.Head = r.Head; c.EyeL = r.EyeL; c.EyeR = r.EyeR; c.Fwd = r.Forward;
                // (0.99) the hands and head in the body's frame, the pelvis
                if (r.Body) { c.Flags |= 2; c.HandL = r.HandL; c.HandR = r.HandR; c.HeadB = r.HeadB; c.Pelvis = r.Pelvis; c.HandWL = r.HandWL; c.HandWR = r.HandWR; }
            }
            n++;
        }
        return n;
    }

    /// <summary>A world point on the screen (0-1), through the camera rendering the scene.</summary>
    public static bool ToScreen(Vector3 p, out Vector2 uv)
    {
        uv = new Vector2(0.5f, 0.5f);
        var cams = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if (cams == null || cams->CameraIndex < 0 || cams->CameraIndex >= 14) return false;
        var camera = cams->CurrentCamera;
        var device = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
        if (camera == null || device == null || device->Width == 0 || device->Height == 0) return false;
        camera->WorldToScreen(p, out var screen);
        uv = new Vector2(screen.X / device->Width, screen.Y / device->Height);
        return float.IsFinite(uv.X) && float.IsFinite(uv.Y);
    }

    private int Intern(string s)
    {
        var h = Hash(System.Text.Encoding.UTF8.GetBytes(s));
        if (nameIndex.TryGetValue(h, out var i)) return i;
        i = Names.Count; Names.Add(s); nameIndex[h] = i;
        return i;
    }

    private static ulong Hash(ReadOnlySpan<byte> b)
    {
        var h = 14695981039346656037ul;   // FNV-1a
        foreach (var x in b) { h ^= x; h *= 1099511628211ul; }
        return h ^ (ulong)b.Length;
    }
}
