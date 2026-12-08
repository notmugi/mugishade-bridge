using System.IO.MemoryMappedFiles;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using CharacterBase = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase;
using SceneObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;
using SceneCameraManager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager;

namespace Lightwarden;

// Capsule shadows (plugin 0.50, add-on 0.47): every visible character near the camera as 17 capsules (pelvis, torso,
// shoulders, neck, head, and three per limb) placed on its skeleton's bones, right before each world-scene render. They
// go to the add-on through their own shared memory (the settings block is too small); its AO pass darkens the ambient
// light around and under them with each capsule's analytic occlusion (Lightwarden-AO.hlsl).
//
// Which characters (plugin 0.51): every game object with a character model that isn't hidden (RenderFlags' model bit,
// as the speaker finder checks) within 80 m of the camera or the player, nearest first, whose body skeleton has the
// human bones below (any model type: 0.50 asked for ModelType Human and the draw object's visible flags, and found no
// one in the user's first test). Last frame's search is kept stage by stage (Last) for the status line and the report.
//
// Bones come from partial skeleton 0 (the body), pose 0, model space, as Brio reads them, made world-space with the draw
// object's transform and its scale factors (CharacterBase 0x2A0 x 0x2A4, Brio's ScaleFactor). Only reads: the model pose
// when Havok has it in sync, else built from the local pose along the parents (never the game's own sync functions).
// Shapes are sized from the skeleton's own bind pose (leg length) with a few per-race factors, and offsets such as the
// head's centre are given in the bind pose's upright frame and carried by the bone, so they follow the pose.
//
// Shared memory (Local\MugiXIV.Capsules.v1, 64 KB; must match capsules.hpp): header 64 bytes (0 magic 'LWCP',
// 4 version, 8 sequence (odd while writing), 12 characters, 16 capsules, 20 frame, 24 flags), then at 64 the characters
// (32 bytes each, floats: bounding sphere centre xyz and radius, first capsule, capsule count, 0, 0) and at 1600 the
// capsules (32 bytes each: end a xyz, radius, end b xyz, 0).
internal sealed unsafe class CapsuleShadows : IDisposable
{
    public const string MappingName = @"Local\MugiXIV.Capsules.v1";
    public const int MappingSize = 65536;
    private const uint Magic = 0x5043574C;   // 'LWCP'
    private const uint Version = 1;
    public const int MaxCharacters = 48, MaxCapsules = 1024;
    private const int HeaderSize = 64, Entry = 32;
    private const int CapsOffset = HeaderSize + MaxCharacters * Entry;   // 1600
    private const float ReferenceLeg = 0.82f;   // hip to ankle of a Hyur-sized body (m): the shapes' radii are for that
    private const float MaxDistance = 80f;      // characters farther from the camera are left out

    private readonly MemoryMappedFile file;
    private readonly MemoryMappedViewAccessor view;
    private readonly byte* basePtr;
    private uint sequence, frame;
    private bool empty;   // the last write had no characters

    // last frame (for the status line and the overlay)
    public int Characters { get; private set; }
    public int Capsules { get; private set; }
    public int Unusable { get; private set; }   // characters with a model but no usable human skeleton
    public long Frames { get; private set; }

    /// <summary>What a frame's search found, stage by stage.</summary>
    public sealed class Stats
    {
        public long Frame;
        public bool FromScene;              // published right before the scene render (else from the frame update)
        public bool HaveCamera, HavePlayer;
        public int Objects, WithModel, Hidden, NotCharacter, TooFar, Candidates;
        public int ModelHuman, ModelOther, DrawFlagsOff;   // for the record (not filters any more)
        public int Sent, NoSkeleton, NoPose, NotHumanoid, PoseUnreadable, BadTransform, Unposed, OutOfRange, NoRoom;
        public string MissingBone = "";
        public float Nearest = float.NaN;   // the nearest candidate's distance (m)

        // every field back to a new object's value, for a frame's search (the two objects are reused, plugin 0.62.x)
        public void Reset(long frame, bool fromScene)
        {
            Frame = frame; FromScene = fromScene; HaveCamera = HavePlayer = false;
            Objects = WithModel = Hidden = NotCharacter = TooFar = Candidates = 0;
            ModelHuman = ModelOther = DrawFlagsOff = 0;
            Sent = NoSkeleton = NoPose = NotHumanoid = PoseUnreadable = BadTransform = Unposed = OutOfRange = NoRoom = 0;
            MissingBone = "";
            Nearest = float.NaN;
        }

        public override string ToString()
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new System.Text.StringBuilder();
            sb.Append(inv, $"objects {Objects}, with a model {WithModel} (hidden {Hidden}, not a character {NotCharacter}, too far {TooFar}), ");
            sb.Append(inv, $"candidates {Candidates}{(float.IsNaN(Nearest) ? "" : $" (nearest {Nearest:0.0} m)")}, sent {Sent}");
            if (NoSkeleton + NoPose + NotHumanoid + PoseUnreadable + BadTransform + Unposed + OutOfRange + NoRoom > 0)
                sb.Append(inv, $"; skipped: no skeleton {NoSkeleton}, no pose {NoPose}, not humanoid {NotHumanoid}{(MissingBone.Length > 0 ? $" (missing {MissingBone})" : "")}, "
                    + $"pose unreadable {PoseUnreadable}, bad transform {BadTransform}, not posed yet {Unposed}, out of range {OutOfRange}, no room {NoRoom}");
            sb.Append(inv, $"; model types: human {ModelHuman}, other {ModelOther}; draw flags off {DrawFlagsOff}; ");
            sb.Append(FromScene ? "from the scene render" : "from the frame update");
            if (!HaveCamera) sb.Append(", no camera");
            if (!HavePlayer) sb.Append(", no player");
            return sb.ToString();
        }
    }
    public Stats Last { get; private set; } = new();
    private Stats statsNext = new();   // filled by the next search, then swapped with Last (so Last is always a whole frame's)
    private enum Fail { None, NoSkeleton, NoPose, NotHumanoid, PoseUnreadable, BadTransform, Unposed, OutOfRange }
    private readonly object overlayLock = new();
    private readonly List<(Vector3 A, Vector3 B, float R)> overlay = new();

    // ---- bones (partial skeleton 0) and shapes
    private enum Bn { Kosi, SeboC, Kubi, Kao, UdeAL, UdeBL, TeL, NakaAL, NakaBL, UdeAR, UdeBR, TeR, NakaAR, NakaBR, AsiAL, AsiBL, AsiDL, AsiEL, AsiAR, AsiBR, AsiDR, AsiER, Count }
    private static readonly string[] BoneNames =
    {
        "j_kosi", "j_sebo_c", "j_kubi", "j_kao",
        "j_ude_a_l", "j_ude_b_l", "j_te_l", "j_naka_a_l", "j_naka_b_l",
        "j_ude_a_r", "j_ude_b_r", "j_te_r", "j_naka_a_r", "j_naka_b_r",
        "j_asi_a_l", "j_asi_b_l", "j_asi_d_l", "j_asi_e_l",
        "j_asi_a_r", "j_asi_b_r", "j_asi_d_r", "j_asi_e_r",
    };
    private static bool Optional(Bn b) => b is Bn.NakaAL or Bn.NakaBL or Bn.NakaAR or Bn.NakaBR;

    private enum Part { Torso, Head, Arm, Leg }
    // an end: bone P (or P to Q at T), plus an offset (forward, up; x the body size, in the bind pose's upright frame)
    // carried by bone Frame
    private readonly record struct End(Bn P, Bn Q = Bn.Count, float T = 0f, Bn Frame = Bn.Count, float Fwd = 0f, float Up = 0f);
    private readonly record struct Shape(End A, End B, float Radius, Part Part);
    private static readonly Shape[] Shapes =
    {
        new(new(Bn.AsiAL, Frame: Bn.Kosi, Up: 0.03f), new(Bn.AsiAR, Frame: Bn.Kosi, Up: 0.03f), 0.095f, Part.Torso),                  // pelvis
        new(new(Bn.Kosi, Frame: Bn.Kosi, Fwd: 0.02f, Up: 0.04f), new(Bn.SeboC, Frame: Bn.SeboC, Fwd: 0.03f), 0.12f, Part.Torso),        // belly and chest
        new(new(Bn.UdeAL, Bn.Kubi, 0.25f, Bn.SeboC, Up: -0.05f), new(Bn.UdeAR, Bn.Kubi, 0.25f, Bn.SeboC, Up: -0.05f), 0.075f, Part.Torso), // shoulders
        new(new(Bn.Kubi), new(Bn.Kao), 0.05f, Part.Torso),                                                                            // neck
        new(new(Bn.Kao, Frame: Bn.Kao, Fwd: 0.02f, Up: 0.09f), new(Bn.Kao, Frame: Bn.Kao, Fwd: 0.02f, Up: 0.09f), 0.105f, Part.Head), // head
        new(new(Bn.UdeAL), new(Bn.UdeBL), 0.048f, Part.Arm),
        new(new(Bn.UdeBL), new(Bn.TeL), 0.04f, Part.Arm),
        new(new(Bn.TeL), new(Bn.NakaBL), 0.035f, Part.Arm),
        new(new(Bn.UdeAR), new(Bn.UdeBR), 0.048f, Part.Arm),
        new(new(Bn.UdeBR), new(Bn.TeR), 0.04f, Part.Arm),
        new(new(Bn.TeR), new(Bn.NakaBR), 0.035f, Part.Arm),
        new(new(Bn.AsiAL), new(Bn.AsiBL), 0.075f, Part.Leg),
        new(new(Bn.AsiBL), new(Bn.AsiDL), 0.055f, Part.Leg),
        new(new(Bn.AsiDL, Frame: Bn.AsiDL, Fwd: -0.01f, Up: -0.035f), new(Bn.AsiEL, Frame: Bn.AsiEL, Fwd: 0.03f), 0.04f, Part.Leg),   // foot
        new(new(Bn.AsiAR), new(Bn.AsiBR), 0.075f, Part.Leg),
        new(new(Bn.AsiBR), new(Bn.AsiDR), 0.055f, Part.Leg),
        new(new(Bn.AsiDR, Frame: Bn.AsiDR, Fwd: -0.01f, Up: -0.035f), new(Bn.AsiER, Frame: Bn.AsiER, Fwd: 0.03f), 0.04f, Part.Leg),
    };

    internal struct Qs { public Vector3 T; public Quaternion R; public Vector3 S; }

    // per skeleton (hkaSkeleton*): bone indices, the body size and the offsets in each frame bone's own space
    private sealed class SkelInfo
    {
        public int BoneCount;
        public readonly int[] Index = new int[(int)Bn.Count];
        public readonly nint[] NamePtr = new nint[(int)Bn.Count];
        public bool Valid;
        public string Missing = "";   // the first required bone it lacks (not humanoid), or why its bind pose failed
        public float Size;   // body size, x the reference
        public readonly Vector3[] Offset = new Vector3[Shapes.Length * 2];
        public long LastUsed;
    }
    private readonly Dictionary<nint, SkelInfo> skeletons = new();

    private readonly struct Candidate
    {
        public readonly CharacterBase* Chara;
        public readonly float Distance;
        public Candidate(CharacterBase* c, float d) { Chara = c; Distance = d; }
    }
    private readonly List<Candidate> candidates = new();
    private readonly float[] charData = new float[MaxCharacters * 8];
    private readonly float[] capData = new float[MaxCapsules * 8];
    private readonly Qs[] cur = new Qs[(int)Bn.Count];

    public CapsuleShadows()
    {
        file = MemoryMappedFile.CreateOrOpen(MappingName, MappingSize, MemoryMappedFileAccess.ReadWrite);
        view = file.CreateViewAccessor(0, MappingSize, MemoryMappedFileAccess.ReadWrite);
        byte* p = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
        basePtr = p + view.PointerOffset;
        sequence = Volatile.Read(ref *(uint*)(basePtr + 8)) & ~1u;
        frame = *(uint*)(basePtr + 20);
        WriteEmpty();
    }

    /// <summary>Right before the world-scene render (main thread; or from the frame update when that isn't running):
    /// this frame's capsules, or none when off. The overlay's copy of them is kept only while it's shown (plugin 0.62.x).</summary>
    public void Publish(bool on, bool fromScene, float sizeScale, bool keepOverlay)
    {
        Frames++;
        var st = statsNext;
        st.Reset(Frames, fromScene);
        if (!on)
        {
            if (!empty) WriteEmpty();
            Characters = Capsules = Unusable = 0;
            statsNext = Last;
            Last = st;
            lock (overlayLock) overlay.Clear();
            return;
        }
        var nChars = 0;
        var nCaps = 0;
        candidates.Clear();
        var mgr = GameObjectManager.Instance();
        if (mgr != null)
        {
            var objects = mgr->Objects.IndexSorted;
            // near the camera or the player (object 0), whichever is nearer
            var camera = Vector3.Zero;
            var sceneCameras = SceneCameraManager.Instance();
            if (sceneCameras != null && sceneCameras->CurrentCamera != null)
            {
                camera = sceneCameras->CurrentCamera->Object.Position;
                st.HaveCamera = float.IsFinite(camera.X) && float.IsFinite(camera.Y) && float.IsFinite(camera.Z);
            }
            var player = Vector3.Zero;
            if (objects.Length > 0 && objects[0].Value != null)
            {
                player = objects[0].Value->Position;
                st.HavePlayer = float.IsFinite(player.X) && float.IsFinite(player.Y) && float.IsFinite(player.Z);
            }
            playerAt = player;   // (plugin 0.74: into the header for the add-on's ripples)
            for (var i = 0; i < objects.Length; i++)
            {
                var go = objects[i].Value;
                if (go == null) continue;
                st.Objects++;
                var draw = go->DrawObject;
                if (draw == null) continue;
                st.WithModel++;
                if (((int)go->RenderFlags & (int)VisibilityFlags.Model) != 0) { st.Hidden++; continue; }
                if (draw->Object.GetObjectType() != SceneObjectType.CharacterBase) { st.NotCharacter++; continue; }
                var chara = (CharacterBase*)draw;
                if ((draw->Flags & 0x09) != 0x09) st.DrawFlagsOff++;
                if (chara->GetModelType() == CharacterBase.ModelType.Human) st.ModelHuman++; else st.ModelOther++;
                Vector3 at = draw->Object.Position;
                var d = float.PositiveInfinity;
                if (st.HaveCamera) d = MathF.Min(d, Vector3.Distance(at, camera));
                if (st.HavePlayer) d = MathF.Min(d, Vector3.Distance(at, player));
                if (!st.HaveCamera && !st.HavePlayer) d = 0f;
                if (!(d < MaxDistance)) { st.TooFar++; continue; }
                candidates.Add(new Candidate(chara, d));
            }
        }
        st.Candidates = candidates.Count;
        candidates.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        if (candidates.Count > 0) st.Nearest = candidates[0].Distance;
        lock (overlayLock)
        {
            overlay.Clear();
            foreach (var c in candidates)
            {
                if (nChars >= MaxCharacters || nCaps + Shapes.Length > MaxCapsules) { st.NoRoom++; continue; }
                var fail = Build(c.Chara, sizeScale, nCaps, out var centre, out var radius, out var missing);
                switch (fail)
                {
                    case Fail.None: break;
                    case Fail.NoSkeleton: st.NoSkeleton++; continue;
                    case Fail.NoPose: st.NoPose++; continue;
                    case Fail.NotHumanoid:
                        st.NotHumanoid++;
                        if (st.MissingBone.Length == 0 && c.Chara->GetModelType() == CharacterBase.ModelType.Human) st.MissingBone = missing;
                        continue;
                    case Fail.PoseUnreadable: st.PoseUnreadable++; continue;
                    case Fail.BadTransform: st.BadTransform++; continue;
                    case Fail.Unposed: st.Unposed++; continue;
                    default: st.OutOfRange++; continue;
                }
                var o = nChars * 8;
                charData[o] = centre.X; charData[o + 1] = centre.Y; charData[o + 2] = centre.Z; charData[o + 3] = radius;
                charData[o + 4] = nCaps; charData[o + 5] = Shapes.Length; charData[o + 6] = 0f; charData[o + 7] = 0f;
                for (var k = 0; keepOverlay && k < Shapes.Length; k++)
                {
                    var q = (nCaps + k) * 8;
                    overlay.Add((new Vector3(capData[q], capData[q + 1], capData[q + 2]), new Vector3(capData[q + 4], capData[q + 5], capData[q + 6]), capData[q + 3]));
                }
                nChars++;
                nCaps += Shapes.Length;
            }
        }
        Write(nChars, nCaps, st.HavePlayer, playerAt);
        st.Sent = nChars;
        Characters = nChars; Capsules = nCaps;
        Unusable = st.NoSkeleton + st.NoPose + st.NotHumanoid + st.PoseUnreadable + st.BadTransform + st.Unposed + st.OutOfRange;
        statsNext = Last;
        Last = st;
        // forget skeletons not seen for a while (zone changes)
        if ((Frames & 255) == 0)
        {
            List<nint>? gone = null;
            foreach (var (k, v) in skeletons) if (Frames - v.LastUsed > 1800) (gone ??= new()).Add(k);
            if (gone != null) foreach (var k in gone) skeletons.Remove(k);
        }
    }

    /// <summary>The capsules sent last frame (world space), for the debug overlay.</summary>
    public void CopyOverlay(List<(Vector3 A, Vector3 B, float R)> into)
    {
        into.Clear();
        lock (overlayLock) into.AddRange(overlay);
    }

    // one character's capsules into capData at first, or why its skeleton can't be used
    private Fail Build(CharacterBase* chara, float sizeScale, int first, out Vector3 centre, out float radius, out string missing)
    {
        centre = default; radius = 0f; missing = "";
        var sk = chara->Skeleton;
        if (sk == null || sk->PartialSkeletonCount < 1 || sk->PartialSkeletons == null) return Fail.NoSkeleton;
        var pose = (nint)sk->PartialSkeletons[0].GetHavokPose(0);
        if (pose == 0) return Fail.NoPose;
        var hk = *(nint*)pose;   // hkaPose.Skeleton (hkaSkeleton*)
        if (hk == 0) return Fail.NoPose;
        var info = Info(hk);
        info.LastUsed = Frames;
        if (!info.Valid) { missing = info.Missing; return Fail.NotHumanoid; }

        var parents = *(nint*)(hk + 0x18);
        var parentCount = *(int*)(hk + 0x20);
        for (var b = 0; b < (int)Bn.Count; b++)
        {
            var idx = info.Index[b];
            if (idx < 0) continue;
            if (!ModelOf(pose, parents, parentCount, idx, 0, out cur[b])) return Fail.PoseUnreadable;
        }

        // world transform (Brio's: the draw object's, scale x CharacterBase 0x2A0 x 0x2A4)
        var obj = &chara->DrawObject.Object;
        Vector3 pos = obj->Position;
        Quaternion rot = obj->Rotation;
        Vector3 objScale = obj->Scale;
        var factor = *(float*)((nint)chara + 0x2A0) * *(float*)((nint)chara + 0x2A4);
        if (!float.IsFinite(factor) || factor <= 0f || factor > 10f) factor = 1f;
        var scl = objScale * factor;
        var scaleAvg = (scl.X + scl.Y + scl.Z) / 3f;
        if (!float.IsFinite(scaleAvg) || scaleAvg < 0.05f || scaleAvg > 20f) return Fail.BadTransform;
        var lenRot = rot.LengthSquared();
        if (!(lenRot > 0.5f && lenRot < 2f)) return Fail.BadTransform;
        rot = Quaternion.Normalize(rot);

        // per-race factors (Human.Customize at 0xA20: race, sex, body type)
        var race = *(byte*)((nint)chara + 0xA20);
        var sex = *(byte*)((nint)chara + 0xA21);
        var bodyType = *(byte*)((nint)chara + 0xA22);
        float torsoK = 1f, headK = 1f, armK = 1f, legK = 1f;
        switch (race)
        {
            case 3: torsoK = 1.8f; headK = 2.2f; armK = 1.5f; legK = 1.5f; break;   // Lalafell: round, big heads, short limbs
            case 5: case 7: torsoK = 1.15f; armK = 1.15f; legK = 1.1f; break;    // Roegadyn, Hrothgar: bulkier
        }
        if (sex == 1) { torsoK *= 0.92f; armK *= 0.85f; }
        if (bodyType == 4) headK *= 1.25f;   // children
        var size = info.Size * scaleAvg * sizeScale;

        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        Span<Vector3> ends = stackalloc Vector3[Shapes.Length * 2];
        Span<float> radii = stackalloc float[Shapes.Length];
        // a pose not filled in yet (a model still loading): every bone in one place
        if (Vector3.DistanceSquared(cur[(int)Bn.Kubi].T, cur[(int)Bn.AsiDL].T) < 0.01f * info.Size * info.Size) return Fail.Unposed;
        for (var s = 0; s < Shapes.Length; s++)
        {
            var sh = Shapes[s];
            var k = sh.Part switch { Part.Torso => torsoK, Part.Head => headK, Part.Arm => armK, _ => legK };
            for (var e = 0; e < 2; e++)
            {
                // offsets grow with the part (a Lalafell's head centre sits as far above its neck as a Hyur's)
                var m = EndPoint(info, e == 0 ? sh.A : sh.B, info.Offset[s * 2 + e] * k);
                var w = pos + Vector3.Transform(scl * m, rot);
                if (!float.IsFinite(w.X) || !float.IsFinite(w.Y) || !float.IsFinite(w.Z) || Vector3.DistanceSquared(w, pos) > 100f * scaleAvg * scaleAvg) return Fail.OutOfRange;
                ends[s * 2 + e] = w;
                min = Vector3.Min(min, w); max = Vector3.Max(max, w);
            }
            radii[s] = sh.Radius * size * k;
        }
        centre = (min + max) * 0.5f;
        for (var s = 0; s < Shapes.Length; s++)
        {
            var q = (first + s) * 8;
            var a = ends[s * 2];
            var b = ends[s * 2 + 1];
            capData[q] = a.X; capData[q + 1] = a.Y; capData[q + 2] = a.Z; capData[q + 3] = radii[s];
            capData[q + 4] = b.X; capData[q + 5] = b.Y; capData[q + 6] = b.Z; capData[q + 7] = 0f;
            radius = MathF.Max(radius, MathF.Max(Vector3.Distance(a, centre), Vector3.Distance(b, centre)) + radii[s]);
        }
        return radius > 0f && radius < 20f ? Fail.None : Fail.OutOfRange;
    }

    // an end in model space: the bone (or between two), plus its offset carried by the frame bone
    private Vector3 EndPoint(SkelInfo info, End e, Vector3 offset)
    {
        var p = Pos(info, e.P);
        if (e.Q != Bn.Count) p = Vector3.Lerp(p, Pos(info, e.Q), e.T);
        if (e.Frame != Bn.Count && info.Index[(int)e.Frame] >= 0)
        {
            var f = cur[(int)e.Frame];
            p += Vector3.Transform(f.S * offset, f.R);
        }
        return p;
    }

    // a bone's position; the hand's far end falls back to the knuckle, else past the wrist along the forearm
    private Vector3 Pos(SkelInfo info, Bn b)
    {
        if (info.Index[(int)b] >= 0) return cur[(int)b].T;
        switch (b)
        {
            case Bn.NakaBL: return info.Index[(int)Bn.NakaAL] >= 0 ? cur[(int)Bn.NakaAL].T : cur[(int)Bn.TeL].T + 0.35f * (cur[(int)Bn.TeL].T - cur[(int)Bn.UdeBL].T);
            case Bn.NakaBR: return info.Index[(int)Bn.NakaAR] >= 0 ? cur[(int)Bn.NakaAR].T : cur[(int)Bn.TeR].T + 0.35f * (cur[(int)Bn.TeR].T - cur[(int)Bn.UdeBR].T);
            default: return cur[(int)Bn.Kosi].T;
        }
    }

    // ---- skeleton info (once per skeleton; checked against the bone names every frame)
    private SkelInfo Info(nint hk)
    {
        var bones = *(nint*)(hk + 0x28);
        var count = *(int*)(hk + 0x30);
        if (bones == 0 || count <= 0 || count > 4096) return new SkelInfo { Missing = $"bones ({count})" };
        if (skeletons.TryGetValue(hk, out var info))
        {
            var same = info.BoneCount == count;
            for (var b = 0; same && b < (int)Bn.Count; b++)
            {
                var idx = info.Index[b];
                if (idx >= 0 && NamePtr(bones, idx) != info.NamePtr[b]) same = false;
            }
            if (same) return info;
        }
        info = new SkelInfo { BoneCount = count };
        skeletons[hk] = info;
        Array.Fill(info.Index, -1);
        for (var i = 0; i < count; i++)
        {
            var name = NamePtr(bones, i);
            if (name == 0) continue;
            for (var b = 0; b < (int)Bn.Count; b++)
                if (info.Index[b] < 0 && NameIs((byte*)name, BoneNames[b])) { info.Index[b] = i; info.NamePtr[b] = name; break; }
        }
        for (var b = 0; b < (int)Bn.Count; b++)
            if (info.Index[b] < 0 && !Optional((Bn)b)) { info.Missing = BoneNames[b]; return info; }   // Valid stays false
        info.Valid = Bind(hk, info);
        if (!info.Valid) info.Missing = "bind pose";
        return info;
    }

    internal static nint NamePtr(nint bones, int i) => *(nint*)(bones + i * 16) & ~(nint)1;   // hkaBone.Name (hkStringPtr, low bit a flag)

    internal static bool NameIs(byte* s, string name)
    {
        for (var k = 0; k < name.Length; k++) if (s[k] != name[k]) return false;
        return s[name.Length] == 0;
    }

    // from the reference (bind) pose: the body size, its upright frame, and each shape end's offset in its frame bone
    private static bool Bind(nint hk, SkelInfo info)
    {
        var parents = *(nint*)(hk + 0x18);
        var parentCount = *(int*)(hk + 0x20);
        var refData = *(nint*)(hk + 0x38);
        var refCount = *(int*)(hk + 0x40);
        if (parents == 0 || refData == 0 || parentCount < info.BoneCount || refCount < info.BoneCount) return false;
        var bind = new Qs[(int)Bn.Count];
        for (var b = 0; b < (int)Bn.Count; b++)
        {
            if (info.Index[b] < 0) continue;
            if (!RefModel(refData, parents, info.Index[b], 0, out bind[b])) return false;
        }
        float Leg(Bn a, Bn k, Bn d) => Vector3.Distance(bind[(int)a].T, bind[(int)k].T) + Vector3.Distance(bind[(int)k].T, bind[(int)d].T);
        var leg = 0.5f * (Leg(Bn.AsiAL, Bn.AsiBL, Bn.AsiDL) + Leg(Bn.AsiAR, Bn.AsiBR, Bn.AsiDR));
        if (!float.IsFinite(leg) || leg < 0.05f || leg > 5f) return false;
        info.Size = leg / ReferenceLeg;
        var up = Vector3.UnitY;
        var toes = (bind[(int)Bn.AsiEL].T - bind[(int)Bn.AsiDL].T) + (bind[(int)Bn.AsiER].T - bind[(int)Bn.AsiDR].T);
        var fwd = new Vector3(toes.X, 0f, toes.Z);
        fwd = fwd.LengthSquared() > 1e-8f ? Vector3.Normalize(fwd) : Vector3.UnitZ;
        for (var s = 0; s < Shapes.Length; s++)
        {
            for (var e = 0; e < 2; e++)
            {
                var end = e == 0 ? Shapes[s].A : Shapes[s].B;
                var off = Vector3.Zero;
                if (end.Frame != Bn.Count && (end.Fwd != 0f || end.Up != 0f) && info.Index[(int)end.Frame] >= 0)
                {
                    var f = bind[(int)end.Frame];
                    var model = info.Size * (end.Fwd * fwd + end.Up * up);
                    var local = Vector3.Transform(model, Quaternion.Conjugate(Quaternion.Normalize(f.R)));
                    off = new Vector3(SafeDiv(local.X, f.S.X), SafeDiv(local.Y, f.S.Y), SafeDiv(local.Z, f.S.Z));
                }
                info.Offset[s * 2 + e] = off;
            }
        }
        return true;
    }

    private static float SafeDiv(float a, float b) => MathF.Abs(b) > 1e-4f ? a / b : a;

    internal static Qs Read(nint p) => new() { T = *(Vector3*)p, R = *(Quaternion*)(p + 16), S = *(Vector3*)(p + 32) };

    // Havok's hkQsTransform multiply: parent * child
    internal static Qs Mul(in Qs a, in Qs b) => new()
    {
        T = a.T + Vector3.Transform(a.S * b.T, a.R),
        R = Quaternion.Normalize(a.R * b.R),
        S = a.S * b.S,
    };

    internal static bool Finite(in Qs q) => float.IsFinite(q.T.X) && float.IsFinite(q.T.Y) && float.IsFinite(q.T.Z)
        && float.IsFinite(q.R.X) && float.IsFinite(q.R.Y) && float.IsFinite(q.R.Z) && float.IsFinite(q.R.W)
        && float.IsFinite(q.S.X) && float.IsFinite(q.S.Y) && float.IsFinite(q.S.Z);

    internal static bool RefModel(nint refData, nint parents, int i, int depth, out Qs m)
    {
        m = Read(refData + i * 48);
        var parent = *(short*)(parents + i * 2);
        if (parent < 0) return Finite(m);
        if (depth > 128 || !RefModel(refData, parents, parent, depth + 1, out var pm)) return false;
        m = Mul(pm, m);
        return Finite(m);
    }

    // a bone's model-space transform from the live pose: hkaPose 0x08 local pose, 0x18 model pose, 0x28 bone flags
    // (bit 0 local dirty, bit 1 model dirty), 0x38 model in sync
    internal static bool ModelOf(nint pose, nint parents, int parentCount, int i, int depth, out Qs m)
    {
        m = default;
        var modelData = *(nint*)(pose + 0x18);
        var modelCount = *(int*)(pose + 0x20);
        if (modelData == 0 || (uint)i >= (uint)modelCount) return false;
        var inSync = *(byte*)(pose + 0x38) != 0;
        var flagData = *(nint*)(pose + 0x28);
        var flagCount = *(int*)(pose + 0x30);
        var flags = flagData != 0 && i < flagCount ? *(uint*)(flagData + i * 4) : 0u;
        if (inSync || (flags & 2u) == 0)
        {
            m = Read(modelData + i * 48);
            return Finite(m);
        }
        if ((flags & 1u) != 0 || depth > 128) return false;
        var localData = *(nint*)(pose + 0x08);
        var localCount = *(int*)(pose + 0x10);
        if (localData == 0 || i >= localCount) return false;
        var local = Read(localData + i * 48);
        var parent = parents != 0 && i < parentCount ? *(short*)(parents + i * 2) : (short)-1;
        if (parent < 0) { m = local; return Finite(m); }
        if (!ModelOf(pose, parents, parentCount, parent, depth + 1, out var pm)) return false;
        m = Mul(pm, local);
        return Finite(m);
    }

    // ---- shared memory
    private void WriteEmpty() => Write(0, 0);

    private Vector3 playerAt;   // (plugin 0.74) this frame's player position (feet), when known

    private void Write(int nChars, int nCaps, bool havePlayer = false, Vector3 player = default)
    {
        sequence += 1;
        Volatile.Write(ref *(uint*)(basePtr + 8), sequence);   // odd: writing
        Thread.MemoryBarrier();
        *(uint*)(basePtr + 0) = Magic;
        *(uint*)(basePtr + 4) = Version;
        *(uint*)(basePtr + 12) = (uint)nChars;
        *(uint*)(basePtr + 16) = (uint)nCaps;
        *(uint*)(basePtr + 20) = ++frame;
        *(long*)(basePtr + 48) = Environment.TickCount64;
        // (plugin 0.74) bit 0: the player's position (at its feet) at 28-39, for the add-on's ripples (ripples.hpp)
        *(uint*)(basePtr + 24) = havePlayer ? 1u : 0u;
        *(float*)(basePtr + 28) = havePlayer ? player.X : 0f;
        *(float*)(basePtr + 32) = havePlayer ? player.Y : 0f;
        *(float*)(basePtr + 36) = havePlayer ? player.Z : 0f;
        fixed (float* c = charData) Buffer.MemoryCopy(c, basePtr + HeaderSize, MaxCharacters * Entry, nChars * Entry);
        fixed (float* c = capData) Buffer.MemoryCopy(c, basePtr + CapsOffset, MaxCapsules * Entry, nCaps * Entry);
        Thread.MemoryBarrier();
        sequence += 1;
        Volatile.Write(ref *(uint*)(basePtr + 8), sequence);
        empty = nChars == 0;
    }

    public void Dispose()
    {
        try { WriteEmpty(); *(uint*)basePtr=0; } catch { /* closing anyway */ }
        view.SafeMemoryMappedViewHandle.ReleasePointer();
        view.Dispose();
        file.Dispose();
    }
}
