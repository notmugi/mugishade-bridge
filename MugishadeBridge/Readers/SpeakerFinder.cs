using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Component.GUI;
using NativeGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using SceneCameraManager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager;

namespace Lightwarden;

// Finds the character whose name is shown in the dialogue box and projects
// their head onto the screen, using the camera that is rendering the scene.
internal sealed unsafe class SpeakerFinder
{
    private readonly IGameGui gameGui;
    private readonly IObjectTable objects;

    public bool Found { get; private set; }
    public nint Object { get; private set; }   // (1.65 Y) the copy picked (its game object), while Found
    public string Name { get; private set; } = "";
    public Vector2 ScreenUv { get; private set; }
    public float Height { get; private set; }
    // Distance from the camera to the head point along the view direction (game units)
    public float ViewDepth { get; private set; }
    // Diagnostics for the /lightwarden window
    public int Matches { get; private set; }
    public int Hidden { get; private set; }
    public int OffScreen { get; private set; }
    public float LastHeight { get; private set; }
    public Vector2 LastUv { get; private set; }
    // (plugin 0.81) aim at the speaker's nearer eye from the skeleton (EyeFinder) before the height estimate
    public bool UseEyes;
    public readonly EyeFinder Eyes = new();
    // what the found point came from: 0 the height estimate, 1 an eye, 2 the head bone's estimate
    public EyeFinder.Source PointSource { get; private set; }
    public int EyeMisses { get; private set; }   // matches on screen whose skeleton gave no usable point (this frame)

    public SpeakerFinder(IGameGui gui, IObjectTable objectTable)
    {
        gameGui = gui;
        objects = objectTable;
    }

    public void Update(bool active)
    {
        Found = false;
        Object = 0;   // (1.65 Y)
        ViewDepth = 0;
        if (!active)
        {
            Name = "";
            return;
        }

        Name = ReadSpeakerName();
        if (Name.Length == 0) return;

        var sceneCameras = SceneCameraManager.Instance();
        if (sceneCameras == null || sceneCameras->CameraIndex < 0 || sceneCameras->CameraIndex >= 14) return;
        var camera = sceneCameras->CurrentCamera;
        if (camera == null || camera->RenderCamera == null) return;
        var device = Device.Instance();
        if (device == null || device->Width == 0 || device->Height == 0) return;
        Vector3 cameraOrigin = camera->RenderCamera->Origin;
        var toLook = (Vector3)camera->LookAtVector - cameraOrigin;
        var forward = toLook.LengthSquared() > 1e-8f ? Vector3.Normalize(toLook) : Vector3.Zero;

        Matches = Hidden = OffScreen = EyeMisses = 0;
        var bestScore = float.MaxValue;
        foreach (var obj in objects)
        {
            if (obj == null || obj.Address == 0) continue;
            var native = (NativeGameObject*)obj.Address;
            // The same test as string.Equals(obj.Name.TextValue, Name, OrdinalIgnoreCase), without a new SeString and string
            // for every object every frame (plugin 0.62.x): plain ASCII names (the game's own GetName, as Dalamud reads it)
            // compare as bytes with ASCII case folding; a name that isn't plain text on either side goes through Dalamud's
            // comparison as before.
            var namePtr = native->GetName();
            var raw = namePtr.HasValue ? namePtr.AsSpan() : ReadOnlySpan<byte>.Empty;
            var match = nameAscii && IsPlainAscii(raw)
                ? System.Text.Ascii.EqualsIgnoreCase(raw, nameBytes)
                : string.Equals(obj.Name.TextValue, Name, StringComparison.OrdinalIgnoreCase);
            if (!match) continue;
            Matches++;

            // Ignore hidden overworld copies while their scene counterpart is speaking.
            var hidden = native->DrawObject == null
                || (native->RenderFlags & FFXIVClientStructs.FFXIV.Client.Game.Object.VisibilityFlags.Model) != 0;
            if (hidden) { Hidden++; continue; }

            // The model's own position when drawn: in cutscenes it can differ from the object's.
            Vector3 root = obj.Position;
            if (native->DrawObject != null)
                root = ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)native->DrawObject)->Position;

            var height = native->GetHeight();
            if (!float.IsFinite(height) || height < 0.3f || height > 6f) height = native->Height;
            if (!float.IsFinite(height) || height < 0.3f || height > 6f) height = 1.0f;
            LastHeight = height;

            // The game's height value is about 57% of the visible height (Urianger, an Elezen
            // of ~2 m, reports 1.16), so eye level is ~1.6x it. If that's off screen (tight
            // framing), walk down the body: any visible point gives the right depth.
            var onScreen = false;
            Vector2 uv = default;
            Vector3 point = root;
            var source = EyeFinder.Source.None;
            if (UseEyes && native->DrawObject != null
                && native->DrawObject->Object.GetObjectType() == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase)
            {
                if (Eyes.TryFind((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)native->DrawObject, cameraOrigin, out var eyes))
                {
                    var visible = camera->WorldToScreen(eyes.Point, out var screen);
                    if (visible)
                    {
                        point = eyes.Point;
                        uv = new Vector2(screen.X / device->Width, screen.Y / device->Height);
                        LastUv = uv;
                        onScreen = true;
                        source = eyes.Source;
                    }
                }
                else EyeMisses++;
            }
            foreach (var f in onScreen ? Array.Empty<float>() : HeadHeights)
            {
                point = root + new Vector3(0, height * f, 0);
                var visible = camera->WorldToScreen(point, out var screen);
                uv = new Vector2(screen.X / device->Width, screen.Y / device->Height);
                LastUv = uv;
                if (visible) { onScreen = true; break; }
            }
            if (!onScreen) { OffScreen++; continue; }

            // Nearest visible copy wins.
            var score = Vector3.Distance(point, cameraOrigin);
            var depth = Vector3.Dot(point - cameraOrigin, forward);
            if (!(score < bestScore) || !MugishadeBridge.SpeakerFocus.Valid(uv, depth)) continue;
            bestScore = score;
            ScreenUv = uv;
            Height = height;
            PointSource = source;
            Object = obj.Address;   // (1.65 Y)
            ViewDepth = depth;
            Found = true;
        }
    }


    private string ReadSpeakerName()
    {
        var addon = gameGui.GetAddonByName("Talk");
        if (addon.Address == 0) return "";
        var unit = (AtkUnitBase*)addon.Address;
        // With the UI hidden (Scroll Lock) the box is still filled in but may not be
        // flagged visible, so accept it then; otherwise only while it is shown.
        if (!unit->IsVisible && !gameGui.GameUiHidden) return "";
        var talk = (FFXIVClientStructs.FFXIV.Client.UI.AddonTalk*)addon.Address;
        var nameNode = talk->AtkTextNode220;
        if (nameNode == null) return "";
        // a new string (and its bytes for the comparison above) only when the box's text changes (plugin 0.62.x)
        var raw = nameNode->NodeText.AsSpan();
        if (!raw.SequenceEqual(talkBytes))
        {
            talkBytes = raw.ToArray();
            talkName = nameNode->NodeText.ToString().Trim();
            nameBytes = System.Text.Encoding.UTF8.GetBytes(talkName);
            nameAscii = IsPlainAscii(nameBytes);
        }
        return talkName;
    }

    // the points tried for the head, as multiples of the game's height value
    private static readonly float[] HeadHeights = { 1.6f, 1.45f, 1.25f, 1.0f, 0.75f, 0.5f };

    // the dialogue box's name as last read: its raw text, the trimmed name made from it, and that name as UTF-8
    private byte[] talkBytes = Array.Empty<byte>();
    private string talkName = "";
    private byte[] nameBytes = Array.Empty<byte>();
    private bool nameAscii = true;

    // plain ASCII text: no NUL, no SeString payload (0x02), nothing above 0x7F. For such text Dalamud's SeString is the bytes
    // as they are, and OrdinalIgnoreCase folds only a-z, so a byte comparison folding a-z gives the same answer.
    private static bool IsPlainAscii(ReadOnlySpan<byte> s)
    {
        foreach (var b in s)
            if (b == 0 || b == 0x02 || b >= 0x80) return false;
        return true;
    }
}
