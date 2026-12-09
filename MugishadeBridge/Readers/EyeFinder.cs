using System.Numerics;
using CharacterBase = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase;
using Qs = Lightwarden.CapsuleShadows.Qs;

namespace Lightwarden;

// (plugin 0.81) A character's eyes and head from its skeleton, for focus: the eyes (j_f_eye_l / j_f_eye_r) are in the
// face's own partial skeleton, the head (j_kao) in the body's (partial 0). Only reads, as the capsule shadows do
// (CapsuleShadows' helpers: the model pose when Havok has it in sync, else built from the local pose).
//
// The face's model space is put onto the body's by matching the two skeletons' j_kao (the face skeleton is attached
// there); when the face has no j_kao of its own its model space is taken as the body's. Eyes farther than 0.6 m (x the
// character's scale) from the head bone are rejected. Without eyes: a point at the front of the face, at eye level,
// carried by the head bone (offsets from the bind pose's upright frame, x the body size from its leg length).
// Forward: the body's bind-pose forward (toes) carried by the head bone, so it turns with the head.
// (plugin 0.99) Also, for "focus on whoever acts": the hands (j_te_l / j_te_r) and the eyes' midpoint (or the estimate) in the
// body's own frame, measured from the pelvis (j_kosi) and turned with it, in metres (x the character's scale), so walking along,
// turning round and the camera don't move them; and the pelvis in the world (how fast the body itself moves).
internal sealed unsafe class EyeFinder
{
    public enum Source : byte { None = 0, Eyes = 1, HeadBone = 2 }

    public struct Result
    {
        public Source Source;
        public Vector3 Head;          // the head bone (world)
        public Vector3 EyeL, EyeR;    // the eyes (world; with HeadBone both are the estimated point)
        public Vector3 Forward;       // the face's forward (world, unit)
        public Vector3 Point;         // the focus point for a camera: the nearer eye, or the estimated point
        public bool Body;             // (0.99) the points below were read
        public Vector3 HandL, HandR, HeadB;   // (0.99) in the body's frame (from the pelvis, turned with it; metres)
        public Vector3 Pelvis;        // (0.99) world
        public Vector3 HandWL, HandWR;   // (0.99.1) the hands in the world (what they hold, for the autofocus)
    }

    private const float EyeFwd = 0.07f, EyeUp = 0.08f;   // the estimate (x body size): front of the face, eye level, from j_kao
    private const float ReferenceLeg = 0.82f;

    private sealed class BodyInfo
    {
        public int Count; public nint KaoName;
        public int Kao = -1;
        public int Kosi = -1, TeL = -1, TeR = -1;   // (0.99) the pelvis and the hands
        public Vector3 FwdLocal = Vector3.UnitZ;   // forward in j_kao's own space (bind pose)
        public Vector3 EyeOffLocal;                // the estimate's offset in j_kao's own space
        public long LastUsed;
    }
    private sealed class FaceInfo
    {
        public int Count; public nint LName, RName;
        public int L = -1, R = -1, Kao = -1;
        public long LastUsed;
    }
    private readonly Dictionary<nint, BodyInfo> bodies = new();
    private readonly Dictionary<nint, FaceInfo> faces = new();
    private long calls;

    /// <summary>The eyes (or the head bone's estimate) of a character model; cameraPos picks the nearer eye.</summary>
    public bool TryFind(CharacterBase* chara, Vector3 cameraPos, out Result r)
    {
        r = default;
        if (chara == null) return false;
        if ((++calls & 4095) == 0) Forget();
        var sk = chara->Skeleton;
        if (sk == null || sk->PartialSkeletonCount < 1 || sk->PartialSkeletons == null) return false;
        var pose0 = (nint)sk->PartialSkeletons[0].GetHavokPose(0);
        if (pose0 == 0) return false;
        var hk0 = *(nint*)pose0;
        if (hk0 == 0) return false;
        var bi = Body(hk0);
        if (bi == null || bi.Kao < 0) return false;
        bi.LastUsed = calls;
        var parents0 = *(nint*)(hk0 + 0x18);
        var parentCount0 = *(int*)(hk0 + 0x20);
        if (!CapsuleShadows.ModelOf(pose0, parents0, parentCount0, bi.Kao, 0, out var kao)) return false;

        // world transform (as CapsuleShadows: the draw object's, scale x CharacterBase 0x2A0 x 0x2A4)
        var obj = &chara->DrawObject.Object;
        Vector3 pos = obj->Position;
        Quaternion rot = obj->Rotation;
        Vector3 objScale = obj->Scale;
        var factor = *(float*)((nint)chara + 0x2A0) * *(float*)((nint)chara + 0x2A4);
        if (!float.IsFinite(factor) || factor <= 0f || factor > 10f) factor = 1f;
        var scl = objScale * factor;
        var scaleAvg = (scl.X + scl.Y + scl.Z) / 3f;
        if (!float.IsFinite(scaleAvg) || scaleAvg < 0.05f || scaleAvg > 20f) return false;
        var lenRot = rot.LengthSquared();
        if (!(lenRot > 0.5f && lenRot < 2f)) return false;
        rot = Quaternion.Normalize(rot);
        Vector3 World(Vector3 m) => pos + Vector3.Transform(scl * m, rot);

        var kaoR = Quaternion.Normalize(kao.R);
        var fwdModel = Vector3.Transform(bi.FwdLocal, kaoR);
        var fwdWorld = Vector3.Transform(fwdModel, rot);
        r.Forward = fwdWorld.LengthSquared() > 1e-8f ? Vector3.Normalize(fwdWorld) : Vector3.UnitZ;
        r.Head = World(kao.T);
        if (!Finite(r.Head)) return false;

        // (0.99) the pelvis and the hands (the body's frame: from the pelvis, turned with it)
        var haveBody = false;
        Qs kosi = default;
        if (bi.Kosi >= 0 && bi.TeL >= 0 && bi.TeR >= 0
            && CapsuleShadows.ModelOf(pose0, parents0, parentCount0, bi.Kosi, 0, out kosi)
            && CapsuleShadows.ModelOf(pose0, parents0, parentCount0, bi.TeL, 0, out var teL)
            && CapsuleShadows.ModelOf(pose0, parents0, parentCount0, bi.TeR, 0, out var teR)
            && kosi.R.LengthSquared() > 0.5f && kosi.R.LengthSquared() < 2f)
        {
            var pelvis = World(kosi.T);
            if (Finite(pelvis))
            {
                r.Pelvis = pelvis;
                r.HandL = BodyOf(kosi, teL.T, scaleAvg); r.HandR = BodyOf(kosi, teR.T, scaleAvg);
                r.HandWL = World(teL.T); r.HandWR = World(teR.T);
                haveBody = Finite(r.HandL) && Finite(r.HandR) && Finite(r.HandWL) && Finite(r.HandWR);
            }
        }

        // the eyes, from whichever other partial skeleton has them (the face)
        for (var p = 1; p < sk->PartialSkeletonCount; p++)
        {
            var pose = (nint)sk->PartialSkeletons[p].GetHavokPose(0);
            if (pose == 0) continue;
            var hk = *(nint*)pose;
            if (hk == 0) continue;
            var fi = Face(hk);
            if (fi == null || fi.L < 0 || fi.R < 0) continue;
            fi.LastUsed = calls;
            var parents = *(nint*)(hk + 0x18);
            var parentCount = *(int*)(hk + 0x20);
            if (!CapsuleShadows.ModelOf(pose, parents, parentCount, fi.L, 0, out var l)) continue;
            if (!CapsuleShadows.ModelOf(pose, parents, parentCount, fi.R, 0, out var rr)) continue;
            var lm = l.T; var rm = rr.T;
            if (fi.Kao >= 0 && CapsuleShadows.ModelOf(pose, parents, parentCount, fi.Kao, 0, out var fk))
            {
                // the face's j_kao onto the body's
                var align = kaoR * Quaternion.Conjugate(Quaternion.Normalize(fk.R));
                lm = kao.T + Vector3.Transform(lm - fk.T, align);
                rm = kao.T + Vector3.Transform(rm - fk.T, align);
            }
            var limit = 0.6f;   // model units (the scale is applied after)
            if (!(Vector3.Distance(lm, kao.T) < limit && Vector3.Distance(rm, kao.T) < limit)) continue;
            r.EyeL = World(lm); r.EyeR = World(rm);
            if (!Finite(r.EyeL) || !Finite(r.EyeR)) continue;
            r.Source = Source.Eyes;
            r.Point = Vector3.DistanceSquared(r.EyeL, cameraPos) <= Vector3.DistanceSquared(r.EyeR, cameraPos) ? r.EyeL : r.EyeR;
            if (haveBody) { r.HeadB = BodyOf(kosi, 0.5f * (lm + rm), scaleAvg); r.Body = Finite(r.HeadB); }
            return true;
        }

        // no eyes: the estimate carried by the head bone
        var estModel = kao.T + Vector3.Transform(kao.S * bi.EyeOffLocal, kaoR);
        var est = World(estModel);
        if (!Finite(est)) return false;
        r.EyeL = r.EyeR = r.Point = est;
        r.Source = Source.HeadBone;
        if (haveBody) { r.HeadB = BodyOf(kosi, estModel, scaleAvg); r.Body = Finite(r.HeadB); }
        return true;
    }

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    // (0.99) a model-space point in the body's frame: from the pelvis, turned back by the pelvis's rotation, in metres
    private static Vector3 BodyOf(in Qs kosi, Vector3 m, float scale)
        => scale * Vector3.Transform(m - kosi.T, Quaternion.Conjugate(Quaternion.Normalize(kosi.R)));

    private BodyInfo? Body(nint hk)
    {
        var bones = *(nint*)(hk + 0x28);
        var count = *(int*)(hk + 0x30);
        if (bones == 0 || count <= 0 || count > 4096) return null;
        if (bodies.TryGetValue(hk, out var info) && info.Count == count
            && (info.Kao < 0 || CapsuleShadows.NamePtr(bones, info.Kao) == info.KaoName)) return info;
        info = new BodyInfo { Count = count };
        bodies[hk] = info;
        int kao = -1, dl = -1, el = -1, dr = -1, er = -1, al = -1, bl = -1;
        for (var i = 0; i < count; i++)
        {
            var name = (byte*)CapsuleShadows.NamePtr(bones, i);
            if (name == null) continue;
            // (0.99) the pelvis and the hands
            if (info.Kosi < 0 && CapsuleShadows.NameIs(name, "j_kosi")) { info.Kosi = i; continue; }
            if (info.TeL < 0 && CapsuleShadows.NameIs(name, "j_te_l")) { info.TeL = i; continue; }
            if (info.TeR < 0 && CapsuleShadows.NameIs(name, "j_te_r")) { info.TeR = i; continue; }
            if (kao < 0 && CapsuleShadows.NameIs(name, "j_kao")) kao = i;
            else if (dl < 0 && CapsuleShadows.NameIs(name, "j_asi_d_l")) dl = i;
            else if (el < 0 && CapsuleShadows.NameIs(name, "j_asi_e_l")) el = i;
            else if (dr < 0 && CapsuleShadows.NameIs(name, "j_asi_d_r")) dr = i;
            else if (er < 0 && CapsuleShadows.NameIs(name, "j_asi_e_r")) er = i;
            else if (al < 0 && CapsuleShadows.NameIs(name, "j_asi_a_l")) al = i;
            else if (bl < 0 && CapsuleShadows.NameIs(name, "j_asi_b_l")) bl = i;
        }
        info.Kao = kao;
        if (kao < 0) return info;
        info.KaoName = CapsuleShadows.NamePtr(bones, kao);

        // the bind pose: forward from the toes, body size from the left leg, both in j_kao's own space
        var parents = *(nint*)(hk + 0x18);
        var parentCount = *(int*)(hk + 0x20);
        var refData = *(nint*)(hk + 0x38);
        var refCount = *(int*)(hk + 0x40);
        if (parents == 0 || refData == 0 || parentCount < count || refCount < count) return info;
        if (!CapsuleShadows.RefModel(refData, parents, kao, 0, out var bk)) return info;
        var fwd = Vector3.UnitZ;
        var size = 1f;
        if (dl >= 0 && el >= 0 && dr >= 0 && er >= 0
            && CapsuleShadows.RefModel(refData, parents, dl, 0, out var qdl) && CapsuleShadows.RefModel(refData, parents, el, 0, out var qel)
            && CapsuleShadows.RefModel(refData, parents, dr, 0, out var qdr) && CapsuleShadows.RefModel(refData, parents, er, 0, out var qer))
        {
            var toes = (qel.T - qdl.T) + (qer.T - qdr.T);
            var f = new Vector3(toes.X, 0f, toes.Z);
            if (f.LengthSquared() > 1e-8f) fwd = Vector3.Normalize(f);
            if (al >= 0 && bl >= 0 && CapsuleShadows.RefModel(refData, parents, al, 0, out var qal) && CapsuleShadows.RefModel(refData, parents, bl, 0, out var qbl))
            {
                var leg = Vector3.Distance(qal.T, qbl.T) + Vector3.Distance(qbl.T, qdl.T);
                if (float.IsFinite(leg) && leg > 0.05f && leg < 5f) size = leg / ReferenceLeg;
            }
        }
        var inv = Quaternion.Conjugate(Quaternion.Normalize(bk.R));
        info.FwdLocal = Vector3.Transform(fwd, inv);
        var off = Vector3.Transform(size * (EyeFwd * fwd + EyeUp * Vector3.UnitY), inv);
        info.EyeOffLocal = new Vector3(SafeDiv(off.X, bk.S.X), SafeDiv(off.Y, bk.S.Y), SafeDiv(off.Z, bk.S.Z));
        return info;
    }

    private FaceInfo? Face(nint hk)
    {
        var bones = *(nint*)(hk + 0x28);
        var count = *(int*)(hk + 0x30);
        if (bones == 0 || count <= 0 || count > 4096) return null;
        if (faces.TryGetValue(hk, out var info) && info.Count == count
            && (info.L < 0 || CapsuleShadows.NamePtr(bones, info.L) == info.LName)
            && (info.R < 0 || CapsuleShadows.NamePtr(bones, info.R) == info.RName)) return info;
        info = new FaceInfo { Count = count };
        faces[hk] = info;
        for (var i = 0; i < count; i++)
        {
            var name = (byte*)CapsuleShadows.NamePtr(bones, i);
            if (name == null) continue;
            if (info.L < 0 && CapsuleShadows.NameIs(name, "j_f_eye_l")) info.L = i;
            else if (info.R < 0 && CapsuleShadows.NameIs(name, "j_f_eye_r")) info.R = i;
            else if (info.Kao < 0 && CapsuleShadows.NameIs(name, "j_kao")) info.Kao = i;
        }
        if (info.L >= 0) info.LName = CapsuleShadows.NamePtr(bones, info.L);
        if (info.R >= 0) info.RName = CapsuleShadows.NamePtr(bones, info.R);
        return info;
    }

    private static float SafeDiv(float a, float b) => MathF.Abs(b) > 1e-4f ? a / b : a;

    // skeletons not used for a while (zone changes)
    private void Forget()
    {
        List<nint>? gone = null;
        foreach (var (k, v) in bodies) if (calls - v.LastUsed > 20000) (gone ??= new()).Add(k);
        if (gone != null) foreach (var k in gone) bodies.Remove(k);
        gone = null;
        foreach (var (k, v) in faces) if (calls - v.LastUsed > 20000) (gone ??= new()).Add(k);
        if (gone != null) foreach (var k in gone) faces.Remove(k);
    }
}
