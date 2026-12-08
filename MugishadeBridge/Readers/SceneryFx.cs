using System.Globalization;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using FFXIVClientStructs.FFXIV.Common.Math;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

namespace Lightwarden;

// (1.76 WF) Scenery's see-through effects take the scene's light: the effects the map places (the zone's layout, LayoutWorld.ActiveLayout,
// type Vfx = 4, and the Vfx instances inside its shared groups), read on the framework thread every half second while the option is on,
// never written. The nearest that can be in view are handed to the add-on as spheres (SharedBridge.PublishSceneryFx):
// only effect pixels inside one are lit, so a spell cast away from them stays as the game draws it. Any error turns the reading off for the
// session (the list then empty: nothing is lit).
internal sealed unsafe class SceneryFx
{
    public const int MaxSpheres = 32;
    public sealed class Entry
    {
        public string Path = "";
        public Vector3 Pos;            // GetTranslation
        public Vector3 Scale = Vector3.One;
        public Vector4 Bounds;         // GetSphereBounds: centre, radius (0: none given)
        public bool Active, Loaded, FromGroup;
        public float FadeFarEnd;
        public float Distance;         // from the camera
        public bool InView;
        public Vector4 Sphere;         // what the add-on gets: centre, radius (m)
    }

    public bool Broken { get; private set; }
    public string BrokenWhy { get; private set; } = "";
    public int Total { get; private set; }               // the map's placed effects (layout + shared groups)
    public int FromGroups { get; private set; }          // ... of them found only inside shared groups
    public int Near { get; private set; }                 // within reach of the camera
    public int InView { get; private set; }               // ... and possibly in view
    public IReadOnlyList<Entry> All => all;                // every one read last
    public IReadOnlyList<Vector4> Spheres => spheres;      // the ones handed over (nearest in view first)
    public Vector3 Origin { get; private set; }

    private readonly List<Entry> all = new();
    private readonly List<Vector4> spheres = new();
    private long lastMs;
    public const float Reach = 300f;                      // m: farther placed effects are left out
    public const float SizeFactor = 1.5f, SizeMargin = 1.0f, MinRadius = 2.0f;   // the sphere: max(bounds' radius, scale, 2 m) x 1.5 + 1 m

    public void Clear() { all.Clear(); spheres.Clear(); Total = FromGroups = Near = InView = 0; }

    // camera: its position, the direction it looks, its vertical field of view (radians) and aspect; force: read now (a capture)
    public void Update(bool want, Vector3 camera, Vector3 forward, float fov, float aspect, bool force)
    {
        if (Broken || (!want && !force)) { if (!want) { spheres.Clear(); } return; }
        var now = Environment.TickCount64;
        if (!force && now - lastMs < 500) return;
        lastMs = now;
        try { Read(camera, forward, fov, aspect); }
        catch (Exception ex)
        {
            Broken = true;
            BrokenWhy = ex.Message;
            Clear();
        }
    }

    private void Read(Vector3 camera, Vector3 forward, float fov, float aspect)
    {
        all.Clear();
        spheres.Clear();
        Total = FromGroups = Near = InView = 0;
        Origin = camera;
        var world = LayoutWorld.Instance();
        var layout = world == null ? null : world->ActiveLayout;
        if (layout == null) return;
        var seen = new HashSet<nint>();
        var key = InstanceType.Vfx;
        if (layout->InstancesByType.TryGetValuePointer(in key, out var vb) && vb != null && vb->Value != null)
            foreach (var entry in *vb->Value)
            {
                var inst = entry.Item2.Value;
                if (inst == null || !seen.Add((nint)inst)) continue;
                Add(inst, false);
            }
        // the effects inside the map's shared groups (prefabs), if the list above doesn't hold them already
        key = InstanceType.SharedGroup;
        if (layout->InstancesByType.TryGetValuePointer(in key, out var gb) && gb != null && gb->Value != null)
            foreach (var entry in *gb->Value)
                Walk((SharedGroupLayoutInstance*)entry.Item2.Value, seen, 0);
        // which can be in view: a sphere within the camera's cone (its larger half-angle, plus the sphere's own size)
        var f = forward.LengthSquared() > 1e-6f ? Vector3.Normalize(forward) : new Vector3(0, 0, -1);
        var half = MathF.Atan(MathF.Tan(Math.Clamp(fov, 0.1f, 3.0f) * 0.5f) * MathF.Max(1f, aspect) * 1.05f);
        var cand = new List<Entry>();
        foreach (var e in all)
        {
            var c = e.Bounds.W > 0f && float.IsFinite(e.Bounds.W) ? new Vector3(e.Bounds.X, e.Bounds.Y, e.Bounds.Z) : e.Pos;
            var size = MathF.Max(MathF.Max(e.Bounds.W > 0f && float.IsFinite(e.Bounds.W) ? e.Bounds.W : 0f, MathF.Max(e.Scale.X, MathF.Max(e.Scale.Y, e.Scale.Z))), MinRadius);
            var r = MathF.Min(size * SizeFactor + SizeMargin, 2000f);
            e.Sphere = new Vector4(c, r);
            var to = c - camera;
            var d = to.Length();
            e.Distance = d;
            if (!e.Active || d - r > Reach || !float.IsFinite(d)) continue;
            Near++;
            var inView = d <= r || MathF.Acos(Math.Clamp(Vector3.Dot(to / MathF.Max(d, 1e-4f), f), -1f, 1f)) - MathF.Asin(Math.Clamp(r / MathF.Max(d, 1e-4f), 0f, 1f)) <= half;
            e.InView = inView;
            if (!inView) continue;
            InView++;
            cand.Add(e);
        }
        cand.Sort((a, b) => (a.Distance - a.Sphere.W).CompareTo(b.Distance - b.Sphere.W));
        for (int i = 0; i < cand.Count && spheres.Count < MaxSpheres; ++i) spheres.Add(cand[i].Sphere);
    }

    private void Walk(SharedGroupLayoutInstance* g, HashSet<nint> seen, int depth)
    {
        if (g == null || depth > 4) return;
        foreach (var c in g->Instances.Instances)
        {
            var node = c.Value;
            if (node == null || node->Instance == null) continue;
            var inst = node->Instance;
            if (inst->Id.Type == InstanceType.Vfx) { if (seen.Add((nint)inst)) { Add(inst, true); FromGroups++; } }
            else if (inst->Id.Type == InstanceType.SharedGroup) Walk((SharedGroupLayoutInstance*)inst, seen, depth + 1);
        }
    }

    private void Add(ILayoutInstance* inst, bool fromGroup)
    {
        var e = new Entry { FromGroup = fromGroup, Active = inst->IsActive };
        try { var s = inst->GetPrimaryPath(); e.Path = s.HasValue ? s.ToString() : ""; } catch { e.Path = ""; }
        try { e.Loaded = inst->IsPrimaryLoaded(); } catch { e.Loaded = false; }
        Vector3 t, sc;
        inst->GetTranslation(&t);
        inst->GetScale(&sc);
        e.Pos = t; e.Scale = sc;
        SphereBounds sb;
        inst->GetSphereBounds(&sb);
        var cp = sb.CenterPoint;
        e.Bounds = new Vector4(cp.X, cp.Y, cp.Z, sb.Radius);
        e.FadeFarEnd = ((VfxLayoutInstance*)inst)->FadeFarEnd;
        all.Add(e);
        Total++;
    }

    // the window's line
    public string Line()
    {
        if (Broken) return "The map's placed effects couldn't be read (" + BrokenWhy + "): off for this session, nothing is lit.";
        return string.Format(CultureInfo.InvariantCulture, "The map has placed {0} effects ({1} inside its groups); {2} within {3:0} m of the camera, {4} can be in view; {5} handed to the add-on.",
            Total, FromGroups, Near, Reach, InView, spheres.Count);
    }

}
