using System.Numerics;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using SceneCameraManager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager;

namespace Lightwarden;

// Memory layout taken from SirenBrink/FFXIV-NativeDoF 0.1.8 (MIT), which verified it
// against the October 16, 2026 game build.
[StructLayout(LayoutKind.Explicit, Size = 0x34)]
internal struct DofParameters
{
    [FieldOffset(0x00)] public byte Updated;
    [FieldOffset(0x01)] public byte ManualCurve;
    [FieldOffset(0x02)] public byte OverrideFocus;
    [FieldOffset(0x04)] public float NearFocus;
    [FieldOffset(0x08)] public float FarFocus;
    [FieldOffset(0x0C)] public float FarBlur;
    [FieldOffset(0x10)] public float NearBlurRate;
    [FieldOffset(0x14)] public float FarBlurRate;
    [FieldOffset(0x18)] public float Unknown18;
    [FieldOffset(0x1C)] public float MaskRate;
    [FieldOffset(0x20)] public float FocusDistance;
    [FieldOffset(0x24)] public float FNumber;
    [FieldOffset(0x28)] public float CocDivisor;
    [FieldOffset(0x2C)] public float PreviousFrameWeight;
    [FieldOffset(0x30)] public float PreviousRangeScale;
}

internal struct DofSnapshot
{
    public bool DofOn;
    public DofParameters P;
    public bool HasBlurPass;
    public byte BlurPassDisabled;
    public float EffectiveFocus;
    public float EffectiveAperture;
    public float CameraDistance;
    public bool HasLens;
    public float FoV;        // render camera vertical field of view (radians)
    public float AspectRatio;
    public float NearPlane;
    public Vector3 CameraOrigin;  // render camera position
    public Vector3 CameraLookAt;  // point the scene camera looks at
}

internal sealed unsafe class DofReader
{
    // (plugin 1.23) the game-memory self-test (GameSelfTest.cs) finds the DoF manager's global (probe dof.manager_slot: the game's
    // own load of it) and vouches for the offsets below (witnesses and ClientStructs checks); until 1.22 the exe's hash had to be
    // the verified build's (patch 7.58: 0x290B498, loaded at 0x668C5).
    internal const int FlagsOffset = 0x4470;
    private const int ParametersOffset = 0x46E8;
    internal const uint DofBit = 1u << 7;

    private readonly nint managerGlobal;
    public bool Available { get; }
    public string Status { get; }

    public DofReader(GameSelfTest selfTest)
    {
        if (!selfTest.Ok(GameFeature.Dof))
        {
            Available = false;
            Status = selfTest.Off(GameFeature.Dof);
            return;
        }
        managerGlobal = selfTest.Live("dof.manager_slot");
        Available = managerGlobal != 0;
        Status = Available ? (selfTest.VerifiedBuild ? "Verified game build; reading native DoF values (read-only)."
                                                     : "Reading native DoF values (read-only; found by the self-test on this game build).")
                           : "Off: the DoF manager wasn't found.";
    }

    /// <summary>Current DoF manager pointer (0 if unavailable).</summary>
    public nint Manager => Available ? *(nint*)managerGlobal : 0;

    public bool TryRead(out DofSnapshot snapshot)
    {
        snapshot = default;
        if (!Available) return false;
        var manager = *(nint*)managerGlobal;
        if (!Ready(manager)) return false;
        var p = (byte*)manager;
        snapshot.DofOn = (*(uint*)(p + FlagsOffset) & DofBit) != 0;
        snapshot.P = *(DofParameters*)(p + ParametersOffset);

        // Values the blur pass actually used on the last rendered frame.
        var parts = *(nint*)(p + 0x4C8);
        var coc = parts == 0 ? 0 : *(nint*)parts;
        if (coc != 0)
        {
            snapshot.HasBlurPass = true;
            snapshot.BlurPassDisabled = *(byte*)(coc + 0xF6);
            snapshot.EffectiveFocus = *(float*)(coc + 0xE0);
            snapshot.EffectiveAperture = *(float*)(coc + 0xE4);
        }

        var cameraManager = CameraManager.Instance();
        var camera = cameraManager == null ? null : cameraManager->Camera;
        snapshot.CameraDistance = camera == null ? float.NaN : camera->Distance;

        // The camera actually rendering the scene (the cutscene camera during cutscenes).
        var sceneCameras = SceneCameraManager.Instance();
        if (sceneCameras != null && sceneCameras->CameraIndex >= 0 && sceneCameras->CameraIndex < 14)
        {
            var sceneCamera = sceneCameras->CurrentCamera;
            var render = sceneCamera == null ? null : sceneCamera->RenderCamera;
            if (render != null && float.IsFinite(render->FoV) && render->FoV > 0.01f && render->FoV < 3.1f
                && float.IsFinite(render->NearPlane) && render->NearPlane > 0)
            {
                snapshot.HasLens = true;
                snapshot.FoV = render->FoV;
                snapshot.AspectRatio = render->AspectRatio;
                snapshot.NearPlane = render->NearPlane;
                snapshot.CameraOrigin = render->Origin;
                snapshot.CameraLookAt = sceneCamera->LookAtVector;
            }
        }
        return true;
    }

    // Same readiness checks the original plugin performs before touching the block.
    internal static bool Ready(nint manager)
    {
        if (manager == 0) return false;
        var p = (byte*)manager;
        if (*(ulong*)(p + 0x4410) != ulong.MaxValue) return false;
        if (*(nint*)(p + 0x4010) == 0 || *(nint*)(p + 0x4030) == 0) return false;
        if (!ChainReady(p, 0x4C0) || !ChainReady(p, 0x4F8)) return false;
        var values = (DofParameters*)(p + ParametersOffset);
        return float.IsFinite(values->CocDivisor) && values->CocDivisor > 0
            && values->Updated <= 1 && values->ManualCurve <= 1 && values->OverrideFocus <= 1;
    }

    private static bool ChainReady(byte* manager, int offset) =>
        *(nint*)(manager + offset + 8) != 0
        && *(uint*)(manager + offset + 0x10) is > 0 and <= 32;
}
