using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using Cam = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager;
using Lightwarden;
namespace MugishadeBridge;

public sealed unsafe class Plugin : IDalamudPlugin
{
    readonly SpeakerFinder speaker; bool speakerFailed; nint lastSpeaker; string? lastFocusMiss;
    readonly FocusScene focusScene = new();
    readonly FocusDirector director = new();
    bool directorFailed; FocusDirector.Reason lastReason;
    readonly Mutex lease; readonly SceneryFx scenery = new();
    readonly IDataManager data; readonly CutDetector cuts = new(); readonly float[] roof = new float[12]; readonly CapsuleShadows caps; bool authored, inside;
    readonly IGameGui gui; readonly IFramework fw; readonly IObjectTable objects; readonly IClientState client; readonly ICondition cond; readonly IPluginLog log;
    readonly GameSelfTest checks; readonly DofReader dof; readonly SunReader sun = new(); readonly MistFloors floors = new();
    readonly Section main, atmos, terrain;
    readonly GroundPlates plates = new(); readonly float[] grid = new float[131072], plateWindow = new float[131072];
    string plateBg = ""; int plateCx, plateCz; bool havePlates, plateDirty; int groundStatus = -1;
    float TerrainHi(float x,float z) => havePlates && MistTerrainMath.At(plateWindow,plateCx,plateCz,x,z,out _,out var hi) ? hi : float.NaN;
    readonly Dictionary<ulong, Vector3> previous = new(), current = new();
    readonly List<(float dist, Vector3 pos, Vector2 vel, float radius)> nearby = new();
    long last, gridTime, lastCaps; uint zone, cut; Vector3 lastFeet, lastCam; float wet; int gx, gz; bool valid, failed;
    public Plugin(IFramework framework, IObjectTable objectTable, IClientState clientState, ICondition condition, ISigScanner scanner, IPluginLog logger, IDataManager dataManager, IGameGui gameGui)
    {
        lease = new Mutex(false, @"Local\MugiXIV.Writer.v1", out bool first); if (!first) { lease.Dispose(); throw new InvalidOperationException("Another Mugi XIV sender is already loaded."); }
        main = new("Camera", 4096, 0x42464f44, 3); atmos = new("Atmos", 4096, 0x5441574c, 1); terrain = new("Ground", 524352, 0x5254574c, 1); caps = new(); data = dataManager; gui = gameGui; speaker = new(gameGui, objectTable); fw = framework; objects = objectTable; client = clientState; cond = condition; log = logger; checks = GameSelfTest.FromGame(scanner, true); dof = new(checks); sun.BuildVerified = checks.Ok(GameFeature.SunRead); var af = director.Set; // Lightwarden plugin defaults that differ from the standalone director defaults.
        af.FClose = 1.4f; af.FMedium = 2f; af.Freedom = 1; af.Actor = af.RowRack = af.TargetHint = af.UseDepth = af.DepthShown = true;
        fw.Update += Update;
    }
    static bool Fin(Vector3 v) => float.IsFinite(v.X + v.Y + v.Z);
    void Clear() { valid = false; lastSpeaker = 0; lastFocusMiss = null; director.Reset(); focusScene.Clear(); lastReason = default; main.Invalidate(8, 40); main.Invalidate(128, 168); main.Invalidate(264, 304); atmos.Invalidate(8, 16); atmos.Invalidate(808, 848); atmos.Invalidate(1152, 1160); atmos.Invalidate(3136, 3144); atmos.Invalidate(2048, 2056); authored = false; cuts.Reset(); caps.Publish(false, false, 1, false); previous.Clear(); floors.Reset(); plates.Reset(); havePlates = plateDirty = false; groundStatus = -1; gridTime = 0; wet = 0; terrain.Begin(8); terrain.U(12, 0); terrain.Tick(48); terrain.End(8); }
    void Update(IFramework _) { if (failed) return; try { Frame(); } catch (Exception e) { failed = true; Clear(); log.Error(e, "Mugi capture stopped; samples will expire."); } }
    void Frame()
    {
        var pl = objects.LocalPlayer; var t = Environment.TickCount64; var cm = Cam.Instance(); var sc = cm != null && cm->CameraIndex is >= 0 and < 14 ? cm->CurrentCamera : null;
        if (!client.IsLoggedIn || pl == null || cond[ConditionFlag.BetweenAreas] || cond[ConditionFlag.BetweenAreas51] || sc == null || sc->RenderCamera == null) { if (valid) Clear(); return; }
        var cam = sc->RenderCamera; Vector3 pos = cam->Origin, look = sc->LookAtVector, feet = pl.Position;
        if (!Fin(pos) || !Fin(look) || !Fin(feet)) { if (valid) Clear(); return; }
        if (!float.IsFinite(cam->FoV) || cam->FoV <= 0 || !float.IsFinite(cam->AspectRatio) || cam->AspectRatio <= 0) { if (valid) Clear(); return; }
        uint z = client.TerritoryType; bool reset = !valid || zone != z || t - last > 500 || Vector3.Distance(lastFeet, feet) > 8;
        if (reset) { Clear(); cut++; var row = data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(z); inside = row?.TerritoryIntendedUse.RowId is 2 or 14; plateBg = row?.Bg.ToString() ?? ""; }
        valid = true; zone = z; float dt = reset ? 0 : Math.Clamp((t - last) * .001f, 0, .25f); var forward = Vector3.Normalize(look - pos); var speed = dt > 0 ? Vector3.Distance(lastCam, pos) / dt : 0; last = t; lastFeet = feet; lastCam = pos;
        var mode = SpeakerFocus.Mode(client.IsGPosing, cond[ConditionFlag.WatchingCutscene], cond[ConditionFlag.WatchingCutscene78], cond[ConditionFlag.OccupiedInCutSceneEvent]);
        cuts.Fine = mode == 1; bool shotCut = cuts.Update(pos, look, cam->FoV); if (shotCut) cut++; sun.Update(); bool have = dof.TryRead(out var d); var env = checks.Ok(GameFeature.EnvTime) ? EnvManager.Instance() : null; int weather = env == null ? -1 : env->ActiveWeather;
        if (checks.Ok(GameFeature.WeatherDrawn)) { var at = checks.Live("env.weather_draw"); if (at != 0) { uint word = *(uint*)at; if ((word & 0xffff00ff) == 0x909000b2) weather = (int)((word >> 8) & 255); } }
        bool roofOk = env != null && checks.Ok(GameFeature.Roof) && RoofCamera.Rows(new ReadOnlySpan<float>((byte*)env + RoofCamera.EnvOffset, 32), pos, roof);
        if (t - lastCaps >= 50) { lastCaps = t; caps.Publish(checks.Ok(GameFeature.Characters) && checks.Ok(GameFeature.Havok), false, 1, false); }
        bool cover = false; float ground = float.NaN; var fwGame = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance(); bool collision = fwGame != null && fwGame->BGCollisionModule != null && BGCollisionModule.Addresses.RaycastMaterialFilter.Value != 0;
        int cx=(int)MathF.Floor(pos.X/4), cz=(int)MathF.Floor(pos.Z/4);
        if (plates.Update(data.GameData,z,plateBg,cx,cz,msg=>log.Warning(msg))) {
            havePlates=plates.Assemble(cx,cz,plateWindow)>0; plateCx=cx; plateCz=cz; plateDirty=true;
        }
        if (collision)
        {
            if (BGCollisionModule.RaycastMaterialFilter(feet + Vector3.UnitY * .4f, -Vector3.UnitY, out var hit, 120f) && float.IsFinite(hit.Point.Y) && hit.Point.Y <= feet.Y + .41f && hit.Point.Y >= feet.Y - 120f) ground = hit.Point.Y;
            cover = BGCollisionModule.RaycastMaterialFilter(pos, Vector3.UnitY, out _, 35f); floors.Frame(z, pos, feet, TerrainHi);
        }
        bool rain = (weather is 7 or 8 or 10) && !cover; wet = Math.Clamp(wet + dt * (rain ? 1f / 3 : -1f / 20), 0, 1);
        authored = cuts.Fine && (authored || have && d.DofOn); scenery.Update(true, pos, forward, cam->FoV, cam->AspectRatio, reset);
        main.Begin(128); var spheres = scenery.Spheres; main.U(132, (uint)spheres.Count << 8); main.V(156, scenery.Origin); static uint Q(float n) => (ushort)(short)Math.Clamp(MathF.Round(n * 8), -32767, 32767); for (int i = 0; i < spheres.Count; i++) { var a = spheres[i]; int b = i < 10 ? 176 + i * 8 : 3768 + (i - 10) * 8; main.U(b, Q(a.X - scenery.Origin.X) | (Q(a.Y - scenery.Origin.Y) << 16)); main.U(b + 4, Q(a.Z - scenery.Origin.Z) | (Q(a.W) << 16)); }
        main.Tick(168); main.End(128);
        bool found = false;
        if (cuts.Fine && !speakerFailed)
        {
            try {
                speaker.UseEyes = checks.Ok(GameFeature.Characters) && checks.Ok(GameFeature.Havok);
                speaker.Update(true);
                found = speaker.Found && SpeakerFocus.Valid(speaker.ScreenUv, speaker.ViewDepth);
            } catch (Exception e) { speakerFailed = true; log.Warning(e, "Speaker tracking unavailable until plugin reload; other captures continue."); }
        }
        string? miss = !cuts.Fine || found || speakerFailed ? null : speaker.Name.Length == 0 ? "no named Talk line" : speaker.Matches == 0 ? "no matching actor" : "no visible, projectable match";
        if (miss != lastFocusMiss && miss != null) log.Information($"DoF: cutscene without speaker target: {miss}");
        lastFocusMiss = miss;
        var subject = found ? speaker.Object : 0;
        if (subject != lastSpeaker) {
            log.Information(found ? $"DoF: dialogue speaker acquired ({speaker.PointSource}), depth {speaker.ViewDepth:F2} m" : "DoF: dialogue speaker lost; director may still have a subject");
            lastSpeaker = subject;
        }
        var uv = found ? speaker.ScreenUv : default;
        float depth = found ? speaker.ViewDepth : 0;
        var afUv = new Vector2(.5f);
        if (mode == 1 && !directorFailed && have && d.HasLens) {
            try {
                focusScene.Raw = checks.Ok(GameFeature.Characters) && checks.Ok(GameFeature.Havok);
                focusScene.Update(pos, speakerFailed ? "" : speaker.Name, gui);
                float daylight = sun.Valid && sun.SkySun.LengthSquared() > .9f ? Math.Clamp((MathF.Asin(Math.Clamp(sun.SkySun.Y,-1,1)) * (180f / MathF.PI) + 8f) / 12f, 0, 1) : 1f;
                director.Update(new FocusDirector.Input {
                    T=t*.001, Cut=reset || shotCut, CamPos=pos, CamLook=look, FoV=d.FoV, Aspect=d.AspectRatio,
                    DofOn=d.DofOn, Authored=authored, AuthFocus=d.P.FocusDistance, AuthF=d.P.FNumber,
                    Speaker=focusScene.Speaker, Text=focusScene.Text, Swing=cuts.LastWasSwing,
                    Night=1-daylight*daylight*(3-2*daylight), Depth=null // No GPU tile-depth producer in Mugishade.
                }, focusScene.Chars.AsSpan(0, focusScene.Count));
                if (director.Valid && FocusScene.ToScreen(director.Point, out var projected)) afUv = projected;
            } catch (Exception e) { directorFailed = true; director.Reset(); log.Warning(e, "Cutscene focus director unavailable until reload; speaker fallback remains active."); }
        } else { director.Reset(); focusScene.Clear(); }
        if (director.Why != lastReason) { lastReason=director.Why; log.Information($"DoF: director {lastReason}; focus {director.Focus:F2} m, shot {director.Shot}"); }
        main.Begin(264); main.U(256, 0x4853574c); main.U(260, 65); main.F(3988, sun.SunUv.X); main.F(3992, sun.SunUv.Y); main.U(3996, sun.SunInFront ? 1u : 0u); SpeakerFocus.WriteAF(main, director.Valid, director.CutNow, director.Valid ? afUv : default, director.Valid ? director.Focus : 0, director.FNumber, (uint)director.Shot); main.Tick(304); main.End(264);
        atmos.Begin(2048); atmos.U(2052, 1); atmos.U(2076, 8); atmos.V(2092, pos); atmos.Tick(2056); atmos.End(2048);
        main.Begin(8); main.U(12, mode); main.U(16, have && d.DofOn ? 1u : 0u); main.U(20, authored ? 1u : 0u); main.F(24, d.P.FocusDistance); main.F(28, d.P.FNumber); main.F(32, d.P.NearBlurRate); main.F(64, cam->FoV); main.F(68, cam->AspectRatio); main.F(72, cam->NearPlane); SpeakerFocus.WriteSpeaker(main, found, uv, depth); main.U(88, cut); main.U(96, sun.Valid ? 1u : 0u); main.V(100, sun.ViewToLight); main.F(112, sun.WorldToLight.Y); main.V(116, sun.SkyView); main.Tick(40); main.End(8);
        atmos.Begin(8); atmos.U(112, float.IsFinite(ground) ? 16u : 0); atmos.F(120, ground); atmos.Tick(16); atmos.End(8);
        atmos.Begin(1152); atmos.U(1156, 1); atmos.F(1180, wet); atmos.F(1184, forward.Y); atmos.F(1188, speed); atmos.F(1192, weather is 15 or 16 ? 1 : 0); atmos.U(1248, roofOk ? 7u : 6u); if (roofOk) for (int j = 0; j < 12; j++) atmos.F(1200 + 4 * j, roof[j]); atmos.V(1252, pos); atmos.U(1264, cut); atmos.V(1268, look); atmos.Tick(1160); atmos.End(1152);
        // Seconds of the rendered Eorzean day, plus one; zero means unavailable (including old senders).
        float seconds = env == null ? float.NaN : env->DayTimeSeconds;
        uint clock = float.IsFinite(seconds) && seconds >= 0 ? 1u + (uint)(seconds % 86400f) : 0u;
        atmos.Begin(3136); atmos.U(3140, 1); atmos.U(3152, gui.GameUiHidden ? (uint)Environment.ProcessId : 0u); atmos.U(3156, z); atmos.U(3160, ((uint)(weather + 1) & 511) | (inside ? 512u : 0) | (clock << 10)); atmos.Tick(3144); atmos.End(3136);
        nearby.Clear(); current.Clear(); foreach (var o in objects) { if (o.ObjectKind is not (ObjectKind.Pc or ObjectKind.BattleNpc or ObjectKind.EventNpc or ObjectKind.Retainer)) continue; Vector3 q = o.Position; float dist = Vector3.DistanceSquared(q, feet); if (!Fin(q) || dist > 48 * 48) continue; var id = o.GameObjectId; current[id] = q; Vector3 dv = dt > 0 && previous.TryGetValue(id, out var old) && Vector3.DistanceSquared(old, q) < 16 ? (q - old) / dt : default; nearby.Add((dist, q, new(dv.X, dv.Z), Math.Clamp(o.HitboxRadius, .35f, 2f))); }
        previous.Clear(); foreach (var a in current) previous.Add(a.Key, a.Value); nearby.Sort(static (a, b) => a.dist.CompareTo(b.dist)); int n = Math.Min(10, nearby.Count);
        static uint Pair(float a, float b) => (ushort)(short)Math.Clamp(MathF.Round(a * 100), -32767, 32767) | ((uint)(ushort)(short)Math.Clamp(MathF.Round(b * 100), -32767, 32767) << 16);
        atmos.Begin(808); atmos.U(812, 16); atmos.V(828, feet); atmos.U(840, (uint)n); for (int i = 0; i < n; i++) { var a = nearby[i]; int j = 1920 + 12 * i; var delta = a.pos - feet; atmos.U(j, Pair(delta.X, delta.Z)); atmos.U(j + 4, Pair(a.vel.X, a.vel.Y)); atmos.U(j + 8, Pair(a.radius, delta.Y)); }
        atmos.Tick(848); atmos.End(808);
        if (t-gridTime>=250 && (plateDirty || floors.Dirty || gridTime==0 || gx!=cx || gz!=cz)) {
            gx=cx; gz=cz; gridTime=t; plateDirty=false;
            plates.Assemble(cx,cz,grid); // collision overrides measured terrain; holes retain the plate floor
            int known=floors.Overlay(grid,cx,cz);
            for(int i=0;i<grid.Length;i+=2) if(grid[i]>grid[i+1] && MathF.Abs(grid[i])<1e6f) (grid[i],grid[i+1])=(grid[i+1],grid[i]);
            terrain.Begin(8); terrain.U(12,known>0?1u:0u); terrain.U(16,(uint)cx); terrain.U(20,(uint)cz); terrain.F(24,4); terrain.U(28,256); terrain.U(32,z); terrain.U(36,(uint)known); terrain.U(40,1); terrain.Grid(grid); terrain.Tick(48); terrain.End(8);
            int status=(havePlates?1:0)|(floors.Gathered>0?2:0); if(status!=groundStatus){groundStatus=status;log.Information($"Ground feed: territory {z}, {known} published cells, terrain plates={havePlates}, collision cells={floors.Gathered}, underfoot hit={float.IsFinite(ground)}");}
        } else terrain.Tick(48);
    }
    public void Dispose() { fw.Update -= Update; plates.Dispose(); caps.Dispose(); terrain.Dispose(); atmos.Dispose(); main.Dispose(); lease.Dispose(); }
}
