using System.Numerics;

namespace Lightwarden;

/// <summary>A character as the autofocus sees it (FocusScene fills these each frame).</summary>
internal struct FocusChar
{
    public int Name;                   // FocusScene.Names index
    public byte Kind, Race, Source;    // ObjectKind; Customize race (0 not human); EyeFinder.Source (0 none, 1 eyes, 2 head bone)
    public byte Flags;                 // 1 the draw object's visible flags are set; (0.99) 2 the body points below were read
    public float Height;               // the game's height value
    public Vector3 Root, Head, EyeL, EyeR, Fwd;
    // (plugin 0.99) for "focus on whoever acts": the object's index + 1 (0 unknown, as in older clips); the hands and the eyes'
    // midpoint in the body's own frame (from the pelvis, turned with it, in metres); the pelvis in the world
    public int Id;
    public Vector3 HandL, HandR, HeadB, Pelvis;
    public Vector3 HandWL, HandWR;     // (plugin 0.99.1) the hands in the world (what they hold), with Flags bit 2
}

// (plugin 0.82) The autofocus director, a focus puller's judgement on what the game tells us (claude/ai-focus-plan-2026-10-30.md).
// No game types here (the clips replay through it offline). Each frame, in a cutscene:
//  - every character with eyes (or a head point) in frame scores by face size, facing the camera, placement, whether they're
//    speaking (once the line has been up a moment), the listener of an over-the-shoulder shot (the speaker big in the
//    foreground, side-on or turned away, another face beyond), the cutscene's own focus distance as a hint (Dawntrail), and
//    a bonus for whoever has the focus now (no hunting);
//  - the best one is held (a challenger must keep winning for 0.4 s), or two faces when one aperture up to "Hold two at most" keeps both sharp;
//  - the f-number comes from the shot's size (the subject's face against the frame), set at each cut;
//  - focus follows the subject exactly; a change of subject within a shot racks with an S-curve in 1/distance, its length
//    growing with the distance moved; a camera cut jumps.
// Nothing chosen: the cutscene's own focus if it has one, else nothing (the shader's own autofocus).
// (plugin 0.97) Three rules, each on by default with its own setting (the fourth, fast swings and zooms not counted as cuts, is
// CutDetector's):
//  - the cutscene's own rack onto something that isn't a face is followed: when the game's focus (on, authored, not its 3 m
//    default) has moved 25 % from where the shot began and stays 35 % or more away from every face in frame, not moving toward
//    any of them, for 0.3 s, focus follows it until it comes back to a face, the faces leave (the next rule) or the shot ends.
//    Only racks: a still authored focus can be well off the face it's meant for (a 2026-10-30 clip: 1.6 m with the face at
//    0.8-1.0 m); and not while it racks toward a face (the same clip: 6 m to 3 m as a face walks in at 2.35 m, away from every
//    face for 0.27 s on the way);
//  - no face worth focusing on mid-shot (none in frame, or only ones too weak ever to take over): the cutscene's own focus
//    when it has one, instead of holding the last face's distance;
//  - a face after a stretch without one (0.6 s or more since the last face, or the director had nothing at all) is snapped to
//    with its shot's f-stop, as at a cut, instead of racked in from a stale distance.
// And with CutDetector's swings (Input.Swing): while a swing lasts and for 0.25 s after, a strong face that comes in while the
// subject is out of frame takes over at once (not after 0.4 s) and is racked to in half the time.
// (plugin 0.99) Four more, each with its own setting:
//  - close-ups (on by default): faces down to 10 cm in front of the camera count (they were skipped nearer than 20 cm, so an
//    extreme close-up went to someone else or held a stale distance); focus goes on the front of the nearer eye (the eye bone
//    is the eyeball's centre, about 1.2 cm behind its surface: 0.5 cm in front of it, the middle of where the visible eye can
//    be), and the f-number is raised, beyond the settings and the freedom below (up to f/22), until 1 cm either side of that
//    stays sharp (blur under 1/1500 of the frame's width). That depends only on how tightly the face is framed: it bites when
//    the frame is under about 20 cm tall at the face (f/2.4 there, f/9 at 10 cm), so ordinary close-ups keep their f-stop;
//  - f-stop freedom in stops (0 by default: exactly the settings): the f-number may move that far for a reason. Each scene (a
//    new cutscene, or a cut that moves the camera 100 m to a place this cutscene hasn't been; cutting back to one keeps its
//    offset) draws its own offset of up to half a stop, kept for the scene, so the variety comes between scenes, not between
//    cuts; night opens up (half a stop at full night); a busy shot (3 or more
//    faces that count: a third of a stop for each beyond two), people running and a fast camera stop down (half a stop each,
//    at most). The shot's part is set at the cut; mid-shot a change must hold for a second, then eases in. All within the
//    freedom; holding two faces and the eye's need go beyond it, as before;
//  - focus on whoever acts (off by default): each character's hands (and 1.5 x their head) moving against their own body (the
//    pelvis's frame, so walking along, turning round and the camera moving don't count; arm swing from walking is taken off by
//    the body's speed). One clearly ahead of the others in frame (0.35 m/s or more, smoothed over a quarter second, and twice
//    the next one's plus 0.05) for 0.2 s takes the focus, and keeps it 1.5 s after it stops being ahead. The speaker wins
//    while their line is up and they're in frame (or over the shoulder), the cutscene's own racks win, a cut starts afresh;
//  - an occasional rack along a row of faces (off by default): in a shot held 2 s with no dialogue for a second, with 3 or
//    more faces in frame at clearly different distances (focused on one, its neighbour blurs 3 times the sharpness limit at
//    the f-stop in use), a share of the shots ("how often") get one slow rack (twice the usual length) from the face in focus
//    to the next one along the row, at a moment between 0.3 and 1.2 s later; held to the end of the shot (dialogue or an
//    actor takes over as usual; never twice in a shot).
// (plugin 0.99.1, add-on 0.99.9) With the add-on's depth map of the frame (DepthMap: 64 x 27 tiles, each one's nearest and farthest
// surface, made a few frames earlier from the camera it carries; used only while that's about this camera), under "See depth"
// (off by default), each with its own setting:
//  - faces hidden behind something (on): a face whose eye's tile has nothing as far as the eye (its farthest surface under 0.85 x
//    the eye's distance less 10 cm) is behind something and doesn't count as in frame;
//  - an object at the cutscene's own distance (on): that distance is its depth of field's focus when that means something, else
//    the camera's target distance (every cutscene camera has one; in Dawntrail the game's focus is exactly it), never the 3 m
//    default. With no face in frame at it (35 %) and something there in the depth (2 or more tiles whose nearest surface is
//    within 12 % of it, at most 40 % of the frame, not a band across it, its middle inside the inner part of the frame), the
//    object competes with the faces like one (its size, its place, x 2.5 for being where the cutscene says, x 1.5 while it's the
//    subject; 0.4 s to take over mid-shot, at once early in a shot or with no face), except while the speaker is in frame facing
//    the camera; focus on its surface (the tiles' nearest);
//  - what a character is holding (on): over the shoulder (the holder side-on or turned away), a hand near the middle of the
//    frame, in front of their body, their head turned to it, nothing much nearer in front of it in the depth, and no other face
//    in frame facing the camera: focus on it (on the nearest surface just in front of the hand, if there is one) after 0.3 s,
//    until 0.4 s after that stops;
//  - an object held up to the camera (off: keeping the face is the usual practice): a character facing the camera and not
//    speaking holds a hand up near the middle of the frame, still (under 0.5 m/s), clearly nearer than their face (the two not
//    sharp together at the f-stop in use): a quick rack to it after 0.4 s, back 0.4 s after it's lowered.
// What a character holds and what's held up win over whoever acts; whoever acts wins over the object. And without the depth (its
// own setting, off): the camera's target distance as the hint in cutscenes without their own depth of field (in the user's clips
// it was on a face in 16 of 38 shots and the 3 m default in most of the rest).
// (1.72 AF) "Calmer focus, from all your clips" (Settings.Calm and one switch per fix, all on by default; all off: exactly 1.71.0). From the
// study of his 1,205 clips (6 h 42 min; focus/HANDBACK.md): a chosen face was sharp, the jumps were the switching. Whoever acts leads 0.5 s,
// needs a face 5 % of the frame, not within 1 s of a change, and keeps the focus 2.5 s; a face with no story reason takes over after 1 s
// on top and 10 % ahead (the listener as before; the speaker facing the camera in the first 1.5 s of their line at once); what's held or
// shown follows its hand (a far holder doesn't count, a new holder is racked) and the object keeps its place in the world; no one-frame
// jump mid-shot; the f-number at one pace, 1.5 stops a second at most (the speaker's eyes stopped down as before); depth subjects start
// after 0.5-0.7 s and end after 0.8 s (at once when the speaker faces the camera, 0.4 s as before when the one holding it speaks); a
// rack that blurs a lot takes longer. And one for shots without a face: the cutscene's own focus on empty air goes on the compact
// surface nearest the frame's middle. (Tried and left out: the object at the cutscene's distance not taken on the far background
// with something in front; it left more shots with no focus at all.)
internal sealed class FocusDirector
{
    public sealed class Settings
    {
        public float FClose = 2.0f, FMedium = 2.8f, FFull = 4.0f, FWide = 8.0f;   // by shot size
        public float FHoldTwo = 5.6f;         // stop down at most this far to keep two faces sharp (0: never)
        public float RackSeconds = 0.8f;      // a typical rack (scaled by how far focus moves)
        public bool AuthoredHint = true;      // lean toward whoever the cutscene's own focus is on
        public bool Listener = true;          // over-the-shoulder: the listener's face
        public float SensorMm = 36f;          // for the two-face check: the sensor width the f-numbers are for (full frame)
        public bool FollowAuthoredRacks = true;   // (0.97) the cutscene's own rack onto something that isn't a face
        public bool AuthoredWhenNoFace = true;    // (0.97) no face mid-shot: the cutscene's own focus instead of holding
        public bool SnapAfterNoFace = true;       // (0.97) a face after a stretch without one: snap, don't rack
        public bool CloseUps = true;              // (0.99) faces down to 10 cm, on the front of the eye, stopped down to keep it sharp
        public float Freedom = 0f;                // (0.99) stops the f-number may move from the settings, for a reason (0: exactly them)
        public bool Actor = false;                // (0.99) focus on whoever acts
        public float ActorSpeed = 0.35f;          // (0.99) ... the movement that counts (m/s, hands against the body)
        public bool RowRack = false;              // (0.99) sometimes rack along a row of faces
        public float RowChance = 0.35f;           // (0.99) ... the share of the shots that allow it
        public int Seed = 0;                      // (0.99, tests) the dice's seed; 0 from the clock
        public bool UseDepth = false;             // (0.99.1) the add-on's depth map: hidden faces, objects, what characters hold
        public bool DepthHidden = true;           // (0.99.1) ... faces hidden behind something don't count
        public bool DepthObjects = true;          // (0.99.1) ... an object at the cutscene's own distance
        public bool DepthHeld = true;             // (0.99.1) ... what a character is holding (over the shoulder)
        public bool DepthShown = false;           // (0.99.1) ... a quick rack to an object held up to the camera
        public bool TargetHint = false;           // (0.99.1) the camera's target distance as the hint in cutscenes without their own DoF
        public bool Fixes0991 = true;             // (0.99.1, tests) the game's 5 m default isn't the cutscene's focus; big faces cut off at the
                                                  // top are in frame; an over-the-shoulder listener's face is 4 % of the frame or more.
                                                  // Off: exactly 0.99 (the window has no switch for it)
        // (1.72 AF) "Calmer focus, from all your clips": the study of his 1,205 clips (focus/HANDBACK.md). The main switch and each fix;
        // main switch off, or every fix off: exactly 1.71.0
        public bool Calm = true;
        public bool CalmActor = true;             // whoever acts: 0.5 s lead, a face 5 % of the frame or more, not within 1 s of a change, kept 2.5 s
        public bool CalmWinner = true;            // a face with no story reason takes over after 1 s on top and 10 % ahead (the listener
                                                  // 0.4 s as before; the speaker facing the camera in the first 1.5 s of their line at once)
        public bool CalmDepthFollow = true;       // what's held or shown follows its hand, a far holder doesn't count, a new holder is
                                                  // racked; the object keeps its place in the world
        public bool CalmNoSnaps = true;           // no one-frame jump mid-shot: a quick rack
        public bool CalmFNumber = true;           // the f-number at one pace, at most 1.5 stops a second (the speaker's eyes stopped down as before)
        public bool CalmDepthHysteresis = true;   // depth subjects start after 0.5-0.7 s and end after 0.8 s (at once when the speaker
                                                  // faces the camera; 0.4 s as before when the one holding it speaks)
        public bool CalmRackLength = true;        // a rack that blurs a lot takes longer (at most 150 px a second at its fastest, 1.6 s at most)
        public bool CalmEmptyAir = true;          // the cutscene's own focus on empty air: the compact surface under the aim instead
        public bool HintFixes = true;             // (1.27.2) from the Nov 7-9 clips: the camera's target distance as the hint never outranks
                                                  // a settled speaker in frame facing the camera, and counts only within TargetHintWindow of
                                                  // a face; a round 5.00 m target is the game's 5 m default too. Off: exactly 1.27.1
    }

    // (0.97) the rules' thresholds
    public const float RackMoved = 0.22f;          // ln(1.25): the cutscene's focus moved 25 % from where the shot began
    public const float OffFace = 0.35f;            // ... and is this far from every face in frame (relative distance)
    public const double OffFaceSeconds = 0.3;      // ... for this long
    public const double ShotSettleSeconds = 0.15;  // where the shot "began": the cutscene's focus over its first 0.15 s
    public const double NoFaceSnapSeconds = 0.6;   // a stretch without a face
    public const double SwingSettleSeconds = 0.25; // after a swing's last such frame: still landing
    // (0.99) close-ups
    public const float NearestFace = 0.1f;         // faces count down to here along the view (0.2 m before, and with CloseUps off)
    public const float EyeFront = 0.005f;          // focus this far in front of the eye bone (x the eye spacing / 5.7 cm) ...
    public const float EyeZone = 0.010f;           // ... and keep this much either side of that sharp
    public const float EyeSpacing = 0.057f;        // a typical eye spacing (the clips: 5.3-7 cm)
    public const float FMaxEye = 22f;              // the eye's need goes no further
    // (0.99) f-stop freedom
    public const double NewSceneGap = 1.0;         // a second or more without the director running: a new cutscene
    public const float LocationJump = 100f;        // a cut that moves the camera this far: a new place
    public const float SceneStops = 0.5f;          // the scene's own offset, at most (and within the freedom)
    // (0.99) whoever acts
    public const float HeadWeight = 1.5f;          // the head's movement counts this much more than a hand's
    public const float WalkAllowance = 0.6f;       // m/s of hand movement taken off for each m/s the body moves (arm swing)
    public const double ActorLeadSeconds = 0.2;    // clearly ahead for this long
    public const double ActorHoldSeconds = 1.5;    // then held this long after
    // (0.99) the row rack
    public const double RowShotSeconds = 2.0;      // the shot held this long
    public const double RowQuietSeconds = 1.0;     // no dialogue for this long
    public const float RowApart = 3f;              // neighbours: focused on one, the other blurs this many times the sharpness limit
    public const float RowRackScale = 2f;          // a slow rack
    // (0.99.1) the depth
    public const float HiddenBy = 0.85f;           // a face is hidden when its tile's farthest surface is nearer than this x the eye (less 10 cm)
    public const float ObjectBand = 0.12f;         // the object's tiles: their nearest surface within 12 % of the cutscene's distance
    public const double HeldStartSeconds = 0.3, PointEndSeconds = 0.4, PointStartSeconds = 0.4;
    public const double FirstMapSeconds = 0.3;     // a shot's first depth map this soon after the cut (the add-on's is a few frames late): the cut's
    public const float StandingSlope = 1.6f;       // an object's tiles: the depth changes at most this x the row's angle (rad) to the next row up or down
    // (1.27.2) the camera's target distance as the hint: its window (relative distance; the cutscene's own focus keeps 0.25). In the Nov
    // 7-9 clips half the hinted shots' targets were more than 10 % from every face, and a face 18 % off took the focus from a facing
    // speaker (x1.9 at 0.25; x1.01 at 0.08)
    public const float TargetHintWindow = 0.08f;

    public enum Reason : byte { None = 0, Speaker = 1, Listener = 2, Face = 3, TwoFaces = 4, Authored = 5, Hint = 6, AuthoredRack = 7, Actor = 8, RowRack = 9, Object = 10, Held = 11, Shown = 12 }

    public Settings Set = new();

    // ---- output
    public bool Valid { get; private set; }
    public float Focus { get; private set; }        // metres along the view direction
    public float FNumber { get; private set; }
    public Vector3 Point { get; private set; }      // the focus point (world), for the screen position
    public int SubjectName { get; private set; } = -1;
    public Reason Why { get; private set; }
    public int Shot { get; private set; }           // 1 close-up, 2 medium, 3 full, 4 wide; 0 none
    public bool CutNow { get; private set; }
    public float TargetFocus { get; private set; }
    public float Score { get; private set; }
    // (1.72 AF) the calmer focus's fixes in force this frame (0: the main switch off): 1 whoever acts calmer; 2 a clear and lasting winner;
    // 4 depth subjects followed in 3D; 8 no one-frame snaps mid-shot; 16 a calmer f-number; 32 depth subjects' start and end; 64 a rack's
    // length from its blur; 128 empty air: the surface under the aim. CalmBits holds them, with 256 when the empty-air fix moved
    // the focus this frame
    private int fx;
    public int CalmBits { get; private set; }
    private bool aimObjOn; private double aimObjShot = double.NaN; private Vector3 aimObjP;
    private bool calmAimActed;
    private double lastChangeT = -1e9, actorTakeT = -1e9;
    private int heldTrackKey = -1, heldTrackHand = -1, shownTrackKey = -1, shownTrackHand = -1;
    private float heldRatio = 1f, shownRatio = 1f;
    private bool objTrack; private Vector3 objTrackP; private float objConfZ;
    private int lastHolder = -3; private float lastPointTarget = 1f;
    private float tanHNow = 0.5f, aspectNow = 16f / 9f;
    // (0.99)
    public float FShot { get; private set; }        // the shot's own f-number (the settings)
    public float Stops { get; private set; }        // the freedom used now (stops; + stopped down)
    public float SceneStopsNow => sceneDraw * MathF.Min(SceneStops, MathF.Max(Set.Freedom, 0f));   // this scene's offset
    public float EyeF { get; private set; }         // the f-number the eye needs (0: none, or the rule off)
    public bool EyeBinds { get; private set; }      // ... and it's what sets the f-number now
    public int Scenes { get; private set; }         // scenes begun (the freedom's offset drawn)
    /// <summary>(0.99) Each input character's action this frame (m/s, walking taken off); 0 without its body points.</summary>
    public readonly float[] CharAct = new float[32];
    // (0.99.1) the depth
    public bool DepthOk { get; private set; }       // this frame's depth map was from this camera (and used)
    public int HiddenNow { get; private set; }      // faces hidden behind something this frame
    public float ObjectDist { get; private set; }   // something at the cutscene's distance this frame: its distance (0 none)
    public int ObjectTiles { get; private set; }    // ... and its tiles
    public float CutDist { get; private set; }      // the cutscene's own distance this frame (0 none)
    public readonly byte[] CharHidden = new byte[32];   // (0.99.1) each character (FocusScene index): 1 its face hidden behind something this frame

    public struct Input
    {
        public double T;
        public bool Cut;                  // the camera cut this frame
        public Vector3 CamPos, CamLook;
        public float FoV, Aspect;         // vertical FoV (radians)
        public bool DofOn, Authored;
        public float AuthFocus, AuthF;    // the game's DoF block
        public int Speaker;               // names index, -1 none
        public int Text;                  // the dialogue line, -1 none
        public bool Swing;                // (0.97) the camera moved as much as a cut this frame, carrying on its own motion (CutDetector)
        public float Night;               // (0.99) 0 day .. 1 night (the visible sun), for the f-stop freedom
        public DepthMap? Depth;           // (0.99.1) the add-on's newest depth map (null: none)
    }

    private struct Cand
    {
        public int Index;
        public Vector3 P;
        public float Z, Sx, Sy, FaceFrac, Facing, Score;
        public bool InFrame, IsSpeaker;
        public float F, Zone;   // (0.99) where to focus for this face (the front of the eye with CloseUps, else Z), and its sharp zone
        public bool Hidden;     // (0.99.1) behind something (the depth): not in frame
    }
    private readonly Cand[] cands = new Cand[32];
    private int nCand;

    // ---- state
    private int curName = -1;          // the subject: its name and where it stood (two copies can share a name)
    private Vector3 curRoot;
    private bool haveCur;
    private int pendName = -1;         // a challenger and since when it's been winning
    private Vector3 pendRoot;
    private double pendSince;
    private int lastSpeaker = -1, lastText = -1;
    private double lineSince = -1e9;
    private float inv = 0f;            // the output's 1/focus
    private float rackFrom, rackDur = 1f;
    private double rackStart = -1e9;
    private float fNow, fTarget;
    private int shotNow, shotPend;
    private double shotPendSince, cutAt = -1e9;
    private double mapCutAt = -1;   // (0.99.1) the cut of the shot whose first depth map has come
    private bool started;
    private bool holdTwo, lastHoldTwo;
    private double lastT;
    // (0.97)
    private float authRef;                 // the cutscene's focus where this shot began (or its last rack came back to a face)
    private float authPrev;                // last frame's (0 none)
    private double offFaceSince = -1;      // since when it's been racked and away from every face (-1 not)
    private bool followAuth;               // following the cutscene's own rack onto something that isn't a face
    private bool authNoFace;               // last frame: the cutscene's own focus because there was no face
    private double lastFaceT = -1e9;       // when a face was last the subject
    private bool lastValid;
    private double swingUntil = -1e9;      // a swing (CutDetector) and its landing
    private float lastAuthRaw;
    private float lastTargetDist = -1f;   // (0.99.1) last frame's camera target distance
    private bool offSubject;               // (0.97, review) the focus left the subject for the cutscene's own (rules 1 and 2), until a face is chosen again
    // (0.99) the scene, the camera's motion
    private double seenT = -1e9;           // the last Update (any)
    private Vector3 seenCam, seenFwd;
    private float sceneDraw;               // this scene's draw, -1..1 (x the scene's offset at most)
    private Random? rng;
    private readonly Vector3[] placeAt = new Vector3[8];   // the places this cutscene has been (the camera at its first shot there)
    private readonly float[] placeDraw = new float[8];     // ... and their draws
    private int nPlaces, placeNext;
    private float camSpeed, camTurn;       // this shot's camera motion, smoothed (m/s, degrees/s)
    private float ctxNow;                  // the shot's nudge (stops) in use
    private double ctxPendSince = -1;
    private float lastEyeNeed;
    private double authMovedT = -1e9;      // the cutscene's own focus last moving (racking)
    // (0.99) the characters' tracks (hands and head against the body, the body's speed)
    private struct Track
    {
        public int Key, Id, Name, Seen;
        public double T;
        public Vector3 Root, Pelvis, HandL, HandR, HeadB;
        public bool Body, HaveAct;
        public float Act, Loco;            // smoothed: the hands' (or 1.5 x the head's) speed in the body's frame; the body's speed (m/s)
        public Vector3 HandWL, HandWR;     // (0.99.1) the hands in the world
        public float HandSpeed;            // (0.99.1) ... the faster one's speed there, smoothed (m/s)
    }
    private readonly Track[] tracks = new Track[48];
    private int nTracks, nextKey = 1, frameNo;
    private readonly int[] charKey = new int[32];      // this frame: each input character's track key (0 none)
    private readonly int[] charSlot = new int[32];     // ... and its slot
    // (0.99) whoever acts
    private int actorKey = -1, actorPend = -1;
    private double actorPendSince, actorUntil = -1e9;
    // (0.99) the row rack
    private double rowShot = double.NaN;   // the shot (its cut's time) the dice were rolled for
    private double rowAt = -1;             // when the rack starts (-1 none)
    private int rowKey = -1;               // the face racked to, held to the end of the shot
    private double lastTalkT = -1e9;
    private readonly int[] rowIdx = new int[32], rowGrp = new int[32];
    // (0.99.1) the depth's subjects: what a character holds, an object held up, an object at the cutscene's distance (each with
    // its own start and end; their last point and distance kept through the end's grace)
    private bool heldOn, shownOn, objOn;
    private double heldSince = -1, heldLost = -1, shownSince = -1, shownLost = -1, objSince = -1, objLost = -1;
    private Vector3 heldP, shownP, objP;
    private float heldZ, shownZ, objZ;
    private int heldName = -1, shownName = -1;
    private int lastPointKind = -1;
    private bool pointHeld;   // (review) a depth subject ended with nothing else to focus on: its distance held (as a face's that leaves)

    /// <summary>(0.97) Frames where a rule decided: the cutscene's rack followed, its focus with no face, a face snapped to.</summary>
    public int RuleFollowFrames { get; private set; }
    public int RuleNoFaceFrames { get; private set; }
    public int RuleSnaps { get; private set; }
    /// <summary>(0.99) Frames the eye's need set the f-number; times focus went to whoever acts; racks along a row.</summary>
    public int RuleEyeFrames { get; private set; }
    public int RuleActorTakeovers { get; private set; }
    public int RuleRowRacks { get; private set; }
    /// <summary>(0.99.1) Frames focused on an object at the cutscene's distance, on what a character holds, on an object held up;
    /// frames with a face hidden behind something.</summary>
    public int RuleObjectFrames { get; private set; }
    public int RuleHeldFrames { get; private set; }
    public int RuleShownFrames { get; private set; }
    public int RuleHiddenFrames { get; private set; }

    public void Reset()
    {
        Valid = false; haveCur = false; curName = pendName = -1; started = false; nCand = 0;
        Shot = shotNow = 0; SubjectName = -1; Why = Reason.None;
        followAuth = false; authNoFace = false; offFaceSince = -1; authRef = 0f; authPrev = 0f; lastValid = false;
        actorKey = actorPend = -1; rowKey = -1; rowAt = -1; EyeF = 0f; EyeBinds = false; Stops = 0f;
        heldOn = shownOn = objOn = false; heldSince = shownSince = objSince = -1; lastPointKind = -1; DepthOk = false; mapCutAt = -1; pointHeld = false;
        aimObjOn = false; CalmBits = 0;   // (1.72 AF)
        Array.Clear(CharAct);   // (none while the director isn't running)
        Array.Clear(CharHidden);
    }

    public void Update(in Input i, ReadOnlySpan<FocusChar> chars)
    {
        // (1.72 AF) the calmer focus's fixes in force
        fx = !Set.Calm ? 0 : (Set.CalmActor ? 1 : 0) | (Set.CalmWinner ? 2 : 0) | (Set.CalmDepthFollow ? 4 : 0) | (Set.CalmNoSnaps ? 8 : 0)
            | (Set.CalmFNumber ? 16 : 0) | (Set.CalmDepthHysteresis ? 32 : 0) | (Set.CalmRackLength ? 64 : 0) | (Set.CalmEmptyAir ? 128 : 0);
        calmAimActed = false;
        // (0.99) a new scene: a new cutscene (a second or more without the director), or a cut 100 m away to a place this
        // cutscene hasn't been (a cut back to one, as when it cuts between two places, keeps that place's offset)
        var dtSeen = i.T - seenT;
        if (dtSeen > NewSceneGap || dtSeen < 0) { nPlaces = 0; NewPlace(i.CamPos); }
        else if (i.Cut && Vector3.Distance(i.CamPos, seenCam) > LocationJump)
        {
            var found = -1; var bestD = LocationJump;
            for (var p = 0; p < nPlaces; p++) { var dd = Vector3.Distance(placeAt[p], i.CamPos); if (dd <= bestD) { bestD = dd; found = p; } }
            if (found >= 0) sceneDraw = placeDraw[found]; else NewPlace(i.CamPos);
        }
        var prevCam = seenCam; var prevFwd = seenFwd;
        seenT = i.T; seenCam = i.CamPos;

        CutNow = i.Cut || !started;
        var fwd = i.CamLook - i.CamPos;
        if (fwd.LengthSquared() < 1e-8f || !(i.FoV > 0.01f && i.FoV < 3f)) { Reset(); return; }
        fwd = Vector3.Normalize(fwd);
        seenFwd = fwd;
        var right = Vector3.Cross(Vector3.UnitY, fwd);
        right = right.LengthSquared() > 1e-8f ? Vector3.Normalize(right) : Vector3.UnitX;
        var up = Vector3.Cross(fwd, right);
        var tanH = MathF.Tan(0.5f * i.FoV);
        var aspect = i.Aspect > 0.3f && i.Aspect < 5f ? i.Aspect : 16f / 9f;
        tanHNow = tanH; aspectNow = aspect;   // (1.72 AF) for a rack's length from its blur
        // (0.99.1) the add-on's depth map, when it's from (about) this camera
        var map = Set.UseDepth ? i.Depth : null;
        var mapOk = map != null && map.Matches(i.CamPos, fwd, tanH);
        DepthOk = mapOk; HiddenNow = 0; ObjectDist = 0f; ObjectTiles = 0;
        Array.Clear(CharHidden);

        if (CutNow) { cutAt = i.T; lastChangeT = i.T; }   // (1.72 AF) lastChangeT: whoever acts waits 1 s after a change
        // (0.99.1) the shot's first depth map, a few frames after its cut: the choices it changes are made as at the cut (a face hidden
        // from the start isn't held 0.4 s and then left with a rack; what's held is focused at once; the focus jumps there)
        // (the cut's own frame doesn't count: what the depth shows isn't weighed at a cut, so a map there makes the next frame the first)
        var firstMap = mapOk && !CutNow && mapCutAt != cutAt && i.T - cutAt <= FirstMapSeconds;
        if (mapOk && !CutNow) mapCutAt = cutAt;
        // (0.97) a swing, a camera move as big as a cut: while it lasts and lands, the face it brings in is taken at once (a
        // whip pan used to count as several cuts, which re-picked at each; now it's one move, and the 0.4 s a new face waits to
        // take over from one that left would land the swing soft)
        if (i.Swing) swingUntil = i.T + SwingSettleSeconds;
        var swinging = !CutNow && i.T <= swingUntil;
        // (0.97) the cutscene's own focus when it means something (the game's DoF on, authored, not its 3 m default), and where
        // it was as the shot began
        // (review) the 3 m default only when it sits there (two frames running), not a rack passing through it
        var atDefault = MathF.Abs(i.AuthFocus - 3.0f) <= 0.02f && MathF.Abs(lastAuthRaw - 3.0f) <= 0.02f;
        // (0.99.1) ... and 5 m, unless it's the camera's target distance: older cutscenes turn the game's depth of field
        // on and leave its focus at 5.00 m (182 of the 244 shots in the user's clips of 2026-11-03, where it chose whoever stood 5 m
        // away over the speaker); Dawntrail's focus is the camera's target distance, which may pass 5 m
        var targetDist = (i.CamLook - i.CamPos).Length();
        var onTarget = MathF.Abs(i.AuthFocus - targetDist) <= 0.002f * MathF.Max(targetDist, 0.5f);
        // (0.99.1, moved here in 1.27.2) the camera's target sitting at a round distance (a multiple of 25 cm; a moving target passing
        // one for a frame isn't): see the hint below
        var targetRound = MathF.Abs(targetDist - MathF.Round(targetDist * 4f) * 0.25f) < 0.001f && (CutNow || MathF.Abs(targetDist - lastTargetDist) < 0.0005f);
        // (1.27.2) ... and a round 5.00 m target with the focus on it is the 5 m default too (32 shots of the Nov 7-9 clips, 5,928 frames:
        // older cutscenes whose camera is aimed exactly 5.00 m away; they counted as an authored focus for every rule)
        var at5 = Set.Fixes0991 && MathF.Abs(i.AuthFocus - 5.0f) <= 0.002f && (!onTarget || (Set.HintFixes && targetRound));   // (no older cutscene in the clips moves its focus: no rack to pass it)
        lastAuthRaw = i.AuthFocus;
        var authOk = i.Authored && i.DofOn && i.AuthFocus > 0.1f && !atDefault && !at5;
        // (0.99.1) the cutscene's own distance: its depth of field's focus when that means something, else the camera's target
        // distance (every cutscene camera has one: in Dawntrail the game's focus is exactly it); never the 3 m default
        var cutDist = authOk ? i.AuthFocus : targetDist > 0.15f && targetDist < 300f && MathF.Abs(targetDist - 3f) > 0.02f ? targetDist : 0f;
        CutDist = cutDist;
        var wasFollow = followAuth;   // (review: before the reset below, so a follow ended by it still counts as a change of subject)
        if (!authOk || CutNow || i.T - cutAt < ShotSettleSeconds || authRef <= 0f)
        {
            authRef = authOk ? i.AuthFocus : 0f; followAuth = false; offFaceSince = -1;
        }
        var authLast = authPrev;
        authPrev = authOk ? i.AuthFocus : 0f;
        // (0.99) the cutscene's own focus moving (8 % a second or more: a rack, even as it eases in): whoever acts doesn't take
        // over meanwhile, nor for a second after
        if (authOk && authLast > 0f && dtSeen > 0 && dtSeen <= 0.25 && MathF.Abs(MathF.Log(i.AuthFocus / authLast)) > 0.08f * (float)dtSeen) authMovedT = i.T;
        if (i.Speaker != lastSpeaker || (i.Text != lastText && i.Text >= 0)) lineSince = i.T;
        lastSpeaker = i.Speaker; lastText = i.Text;
        var speakerSettled = i.Speaker >= 0 && i.T - lineSince >= 0.25;
        if (i.Text >= 0 || i.Speaker >= 0) lastTalkT = i.T;

        // (0.99) the camera's motion in this shot (smoothed over 0.3 s), for the freedom
        if (CutNow || !(dtSeen > 0 && dtSeen <= 0.25)) { camSpeed = 0f; camTurn = 0f; }
        else
        {
            var a = 1f - MathF.Exp(-(float)dtSeen / 0.3f);
            camSpeed += (Vector3.Distance(i.CamPos, prevCam) / (float)dtSeen - camSpeed) * a;
            var turn = MathF.Acos(Math.Clamp(Vector3.Dot(fwd, prevFwd), -1f, 1f)) * 180f / MathF.PI;
            camTurn += (turn / (float)dtSeen - camTurn) * a;
        }

        // (0.99) the characters' tracks: how much each is acting, how fast each moves
        UpdateTracks(i, chars);

        // ---- the candidates
        nCand = 0;
        var minZ = Set.CloseUps ? NearestFace : 0.2f;
        for (var k = 0; k < chars.Length && k < charKey.Length && nCand < cands.Length; k++)
        {
            ref readonly var c = ref chars[k];
            if (c.Source == 0) continue;
            var p = Vector3.DistanceSquared(c.EyeL, i.CamPos) <= Vector3.DistanceSquared(c.EyeR, i.CamPos) ? c.EyeL : c.EyeR;
            var v = p - i.CamPos;
            var z = Vector3.Dot(v, fwd);
            if (z < minZ) continue;
            ref var d = ref cands[nCand++];
            d = default;
            d.Index = k; d.P = p; d.Z = z;
            d.Sx = Vector3.Dot(v, right) / (z * tanH * aspect);
            d.Sy = Vector3.Dot(v, up) / (z * tanH);
            d.InFrame = MathF.Abs(d.Sx) < 0.97f && MathF.Abs(d.Sy) < 0.97f;
            d.FaceFrac = 0.22f / (2f * z * tanH);
            var dir = Vector3.Normalize(v);
            var cf = c.Fwd.LengthSquared() > 1e-6f ? Vector3.Normalize(c.Fwd) : -dir;
            d.Facing = Vector3.Dot(cf, -dir);
            // (0.99.1) a big face looking at the camera with its eyes just above the frame and its mouth still in it (a tight close-up,
            // or a tall character framed low) is in frame: in 10 shots of the user's clips the focus went past such a face to someone
            // far behind
            if (Set.Fixes0991 && !d.InFrame && MathF.Abs(d.Sx) < 0.97f && d.Sy >= 0.97f && d.Sy - 0.636f * d.FaceFrac < 0.97f && d.FaceFrac >= 0.3f && d.Facing >= 0.35f)
                d.InFrame = true;
            d.IsSpeaker = i.Speaker >= 0 && c.Name == i.Speaker;
            d.F = z;
            if (Set.CloseUps)
            {
                // (0.99) the front of the eye: the eye bone is the eyeball's centre (the eyes' spacing gives the face's size)
                var s = 1f;
                if (c.Source == 1)
                {
                    var spacing = Vector3.Distance(c.EyeL, c.EyeR);
                    if (spacing > 0.02f && spacing < 0.15f) s = Math.Clamp(spacing / EyeSpacing, 0.5f, 1.6f);
                }
                d.F = MathF.Max(z - EyeFront * s, 0.5f * NearestFace);
                d.Zone = EyeZone * s;
            }
            // (0.99.1) behind something: nothing in the eye's tile is as far as the eye
            if (mapOk && Set.DepthHidden && d.InFrame && map!.Tile(p, out var ti, out var mz))
            {
                var far = map.Max[ti];
                if (far > 0f && far < HiddenBy * mz - 0.1f)
                {
                    d.InFrame = false; d.Hidden = true; HiddenNow++;
                    if (k < CharHidden.Length) CharHidden[k] = 1;
                }
            }
        }
        if (HiddenNow > 0) RuleHiddenFrames++;
        // (review) the shot's first map counts as its cut for the choice of face only when it hides one (a map that changes nothing
        // changes nothing: no lost current-subject bonus, no snap)
        var mapCut = firstMap && HiddenNow > 0;

        // over the shoulder: the speaker close, big, side-on or turned away (or their face cut by the frame), with another face
        // in frame beyond them facing the camera
        var ots = -1;
        if (Set.Listener && speakerSettled)
        {
            for (var a = 0; a < nCand; a++)
            {
                ref var s = ref cands[a];
                if (!s.IsSpeaker) continue;
                var nearFrame = MathF.Abs(s.Sx) < 1.4f && MathF.Abs(s.Sy) < 1.6f;
                if (!nearFrame || !(s.Facing < 0.35f || !s.InFrame)) continue;
                for (var b = 0; b < nCand; b++)
                {
                    ref var l = ref cands[b];
                    if (b == a || l.IsSpeaker || !l.InFrame || l.Facing < 0.4f || l.Z < s.Z * 1.3f) continue;
                    // (0.99.1) a listener whose face is at least 4 % of the frame's height: the user's clips' listeners were 4.5-27 %;
                    // a face 2.6 % tall 20 m behind a speaker at 1 m took the focus from her
                    if (Set.Fixes0991 && l.FaceFrac < 0.04f) continue;
                    if (ots < 0 || l.FaceFrac > cands[ots].FaceFrac) ots = b;
                }
            }
        }

        var best = -1; var second = -1;
        var authHint = Set.AuthoredHint && i.Authored && i.DofOn && i.AuthFocus > 0.1f && MathF.Abs(i.AuthFocus - 3.0f) > 0.02f && !at5;
        var hintDist = i.AuthFocus;
        // (0.99.1) in cutscenes without their own depth of field: the camera's target distance (an option)
        // (review of the user's clips) not a round distance (a multiple of 25 cm): such targets were on a face in a quarter of the shots
        // (other targets: 45 %), and a 4.00 m one took the focus from the speaker
        // (targetRound, above: sitting there, as a moving target passing a round value for a frame is still one)
        var targetHint = false;
        if (!authHint && Set.AuthoredHint && Set.TargetHint && !authOk && cutDist > 0f && !targetRound) { authHint = true; hintDist = cutDist; targetHint = true; }
        lastTargetDist = targetDist;
        // (1.27.2) the target hint's weight on the faces: only within TargetHintWindow of a face, and none while a settled speaker in frame
        // faces the camera (in the Nov 7-9 clips it left such a speaker blurred for 61.5 s: Soroban's 609 px face blurred 33 px for 34 s,
        // the focus on Hancock 18 % from a 3.80 m target, x1.9 against her x2.0). With no face chosen it still sets the focus (below).
        var hintBoost = authHint;
        var hintWin = 0.25f;
        if (targetHint && Set.HintFixes)
        {
            hintWin = TargetHintWindow;
            if (speakerSettled)
                for (var a = 0; a < nCand; a++)
                    if (cands[a].IsSpeaker && cands[a].InFrame && cands[a].Facing >= 0.35f) { hintBoost = false; break; }
        }
        for (var a = 0; a < nCand; a++)
        {
            ref var d = ref cands[a];
            if (!d.InFrame) continue;
            ref readonly var c = ref chars[d.Index];
            var score = MathF.Sqrt(Math.Clamp(d.FaceFrac / 0.12f, 0.02f, 2.0f));
            score *= Facing(d.Facing);
            var place = 1f - 0.35f * d.Sx * d.Sx - 0.2f * d.Sy * d.Sy;
            if (MathF.Abs(d.Sx) > 0.85f || MathF.Abs(d.Sy) > 0.85f) place *= 0.6f;
            score *= MathF.Max(place, 0.2f);
            if ((c.Flags & 1) == 0) score *= 0.5f;
            if (c.Kind is 8 or 9 or 15) score *= 0.4f;   // mounts, minions, ornaments
            if (NameEmpty(c, i) && c.Kind != 1) score *= 0.45f;   // unnamed extras (the player is unnamed in cutscenes too)
            // the speaker: most of all when we see their face; side-on or turned away, much less (over the shoulder)
            if (d.IsSpeaker) score *= !speakerSettled ? 1.3f : d.Facing >= 0.35f ? 2.0f : d.Facing > -0.2f ? 1.25f : 1.0f;
            // (0.99.1) the speaker big in the foreground, turned away, with no listener in frame to put the focus on: they're the subject
            // (the focus went 20 m past a speaker filling half the frame to a face 2.6 % tall)
            if (Set.Fixes0991 && d.IsSpeaker && speakerSettled && d.Facing < 0.35f && d.FaceFrac >= 0.2f && ots < 0) score *= 2f;
            if (a == ots) score *= 2.4f;
            if (hintBoost)
            {
                var rel = MathF.Abs(d.Z - hintDist) / MathF.Max(hintDist, 0.3f);
                score *= 1f + 1.5f * MathF.Exp(-(rel / hintWin) * (rel / hintWin));
            }
            if (haveCur && !CutNow && !mapCut && IsCur(c)) score *= 1.5f;
            d.Score = score;
            if (best < 0 || score > cands[best].Score) { second = best; best = a; }
            else if (second < 0 || score > cands[second].Score) second = a;
        }

        // (0.97) the cutscene's own rack onto something that isn't a face: with faces in frame, moved 25 % this shot and 35 % or
        // more from every one of them, not moving toward any, for 0.3 s; followed until it comes back to a face (or the faces
        // leave: no face at all is the next rule's)
        if (Set.FollowAuthoredRacks && authOk && authRef > 0f && !CutNow)
        {
            var away = true; var anyFace = false; var nearing = false;
            for (var a = 0; a < nCand; a++)
            {
                if (!cands[a].InFrame) continue;
                anyFace = true;
                if (MathF.Abs(cands[a].Z - i.AuthFocus) / MathF.Max(i.AuthFocus, 0.3f) < OffFace) away = false;
                // racking toward this face (a rack onto a face passes through values away from every face)
                if (authLast > 0f && MathF.Abs(MathF.Log(i.AuthFocus / cands[a].Z)) < MathF.Abs(MathF.Log(authLast / cands[a].Z)) - 1e-4f) nearing = true;
            }
            var racked = MathF.Abs(MathF.Log(i.AuthFocus / authRef)) > RackMoved;
            if (followAuth)
            {
                if (!away || !anyFace) { followAuth = false; authRef = i.AuthFocus; offFaceSince = -1; }   // back on a face: the new reference
            }
            else if (racked && away && anyFace && !nearing)
            {
                if (offFaceSince < 0) offFaceSince = i.T;
                if (i.T - offFaceSince >= OffFaceSeconds) followAuth = true;
            }
            else offFaceSince = -1;
        }
        else if (!Set.FollowAuthoredRacks) { followAuth = false; offFaceSince = -1; }

        // ---- the subject (a challenger must win for 0.4 s within a shot)
        int chosen = -1;
        var hold = false;   // the subject left the frame and nothing strong replaces it: keep the focus where it was
        if (best >= 0 && cands[best].Score > 0.06f)
        {
            ref readonly var bc = ref chars[cands[best].Index];
            if (CutNow || mapCut || !haveCur || IsCur(bc)) { chosen = best; pendName = -1; }
            else
            {
                var curIdx = -1;
                for (var a = 0; a < nCand; a++) if (cands[a].InFrame && IsCur(chars[cands[a].Index])) curIdx = a;
                if (curIdx < 0)
                {
                    // the subject left the frame: a strong face takes over (after 0.4 s), a weak one doesn't
                    var same = pendName == bc.Name && Vector3.Distance(pendRoot, bc.Root) < 1.5f;
                    if (!same) { pendName = bc.Name; pendRoot = bc.Root; pendSince = i.T; }
                    if (cands[best].Score >= 0.3f && (i.T - pendSince >= 0.4 || swinging || SpeakerNow(best, speakerSettled, i.T))) { chosen = best; pendName = -1; }
                    else { hold = true; pendRoot = bc.Root; }
                }
                else
                {
                    var same = pendName == bc.Name && Vector3.Distance(pendRoot, bc.Root) < 1.5f;
                    if (!same) { pendName = bc.Name; pendRoot = bc.Root; pendSince = i.T; }
                    // (1.72 AF) a challenger with no story reason (not the speaker, settled or not, nor the listener) must stay on top 1 s and be 10 %
                    // ahead; the speaker of the line, settled, in frame and facing the camera, takes over at once (the challenger's 0.4 s was the lag
                    // at every line; whoever acts used to hide it by chance, racking to a speaker who gestured first)
                    var story = cands[best].IsSpeaker || best == ots;
                    var fix2 = (fx & 2) != 0 && !story;
                    chosen = SpeakerNow(best, speakerSettled, i.T)
                        || i.T - pendSince >= (fix2 ? 1.0 : 0.4) && (!fix2 || cands[best].Score >= 1.1f * cands[curIdx].Score) ? best : curIdx;
                    if (chosen == best) pendName = -1; else pendRoot = bc.Root;
                }
            }
        }

        // ---- (0.99) whoever acts: one clearly ahead of the others in frame takes the focus and keeps it a while
        var actorIdx = -1;
        var speakerSeen = false;
        if (i.Speaker >= 0)
        {
            if (ots >= 0) speakerSeen = true;
            else for (var a = 0; a < nCand; a++) if (cands[a].IsSpeaker && cands[a].InFrame) speakerSeen = true;
        }
        var actorBlocked = !Set.Actor || CutNow || speakerSeen || followAuth || i.T - authMovedT < 1.0;
        if (actorBlocked) { actorKey = -1; actorPend = -1; }
        else
        {
            float e1 = 0f, e2 = 0f; var a1 = -1;
            for (var a = 0; a < nCand; a++)
            {
                ref var d = ref cands[a];
                if (!d.InFrame || d.Score < 0.1f) continue;
                ref readonly var c = ref chars[d.Index];
                if (c.Kind is 8 or 9 or 15 || (c.Flags & 2) == 0) continue;
                var e = d.Index < CharAct.Length ? CharAct[d.Index] : 0f;
                if (e > e1) { e2 = e1; e1 = e; a1 = a; } else if (e > e2) e2 = e;
            }
            // (1.72 AF, CalmActor) a face 5 % of the frame or more, 0.5 s ahead, not within 1 s of a change; then kept 2.5 s at least
            var fix1 = (fx & 1) != 0;
            var leader = a1 >= 0 && e1 >= Set.ActorSpeed && e1 >= 2f * e2 + 0.05f && (!fix1 || cands[a1].FaceFrac >= 0.05f) ? charKey[cands[a1].Index] : -1;
            if (leader > 0 && leader == actorPend)
            {
                if (i.T - actorPendSince >= (fix1 ? 0.5 : ActorLeadSeconds) && (!fix1 || actorKey == leader || i.T - lastChangeT >= 1.0))
                {
                    if (actorKey != leader) { actorKey = leader; RuleActorTakeovers++; actorTakeT = i.T; }
                    actorUntil = fix1 ? Math.Max(i.T + ActorHoldSeconds, actorTakeT + 2.5) : i.T + ActorHoldSeconds;
                }
            }
            else { actorPend = leader; actorPendSince = i.T; }
            if (actorKey > 0)
            {
                if (i.T <= actorUntil) for (var a = 0; a < nCand; a++) if (cands[a].InFrame && charKey[cands[a].Index] == actorKey) actorIdx = a;
                if (actorIdx < 0) actorKey = -1;   // out of frame, or the hold is over
            }
        }
        if (actorIdx >= 0) { chosen = actorIdx; hold = false; pendName = -1; }

        // ---- (0.99.1) what the depth shows: what a character holds (over the shoulder), an object held up to the camera, an object
        // at the cutscene's own distance
        var heldCond = false; var shownCond = false; var objCond = false;
        int heldHandNow = -1, shownKeyNow = -1, shownHandNow = -1; float heldRatioNow = 1f, shownRatioNow = 1f; var heldKeyFound = -1;   // (1.72 AF)
        if (mapOk && !followAuth && !CutNow)
        {
            var bestCentre = float.MaxValue; var heldKeyNow = -1;
            if (Set.DepthHeld || Set.DepthShown)
            {
                for (var k = 0; k < chars.Length && k < charKey.Length; k++)
                {
                    ref readonly var c = ref chars[k];
                    if ((c.Flags & 2) == 0 || c.Source == 0 || c.Kind is 8 or 9 or 15) continue;
                    var eye = 0.5f * (c.EyeL + c.EyeR);
                    var toCam = i.CamPos - eye;
                    if (toCam.LengthSquared() < 1e-6f || c.Fwd.LengthSquared() < 1e-6f) continue;
                    var cfw = Vector3.Normalize(c.Fwd);
                    var facing = Vector3.Dot(cfw, Vector3.Normalize(toCam));
                    var faceIdx = -1;
                    for (var a = 0; a < nCand; a++) if (cands[a].Index == k) faceIdx = a;
                    for (var hnd = 0; hnd < 2; hnd++)
                    {
                        var h = hnd == 0 ? c.HandWL : c.HandWR;
                        var vh = h - i.CamPos;
                        var zh = Vector3.Dot(vh, fwd);
                        if (!(zh > 0.15f)) continue;
                        var hx = Vector3.Dot(vh, right) / (zh * tanH * aspect);
                        var hy = Vector3.Dot(vh, up) / (zh * tanH);
                        if (!map!.Tile(h, out var ht, out var mz)) continue;
                        if ((fx & 4) != 0 && zh > 0.22f / (2f * 0.04f * tanH)) continue;   // (1.72 AF) a holder too far away to matter
                        var near = map.Min[ht];
                        if (!(near > 0f) || near < 0.8f * mz) continue;   // not seen: something much nearer in front of it
                        // its surface: the tile's nearest when that's just in front of the hand (what it holds), else the hand
                        var focusZ = near <= mz && near >= 0.85f * mz ? zh * near / mz : zh;
                        if (Set.DepthHeld && facing < 0.35f && MathF.Abs(hx) < 0.65f && MathF.Abs(hy) < 0.75f)
                        {
                            var look = Vector3.Dot(cfw, Vector3.Normalize(h - eye));
                            var flat = new Vector3(cfw.X, 0f, cfw.Z);
                            var front = flat.LengthSquared() > 1e-6f ? Vector3.Dot(h - c.Pelvis, Vector3.Normalize(flat)) : 0f;
                            var centre = hx * hx + hy * hy;
                            if ((fx & 4) != 0 && heldOn && charKey[k] == heldTrackKey && hnd == heldTrackHand) centre -= 10f;   // (1.72 AF) the one followed first
                            if (look > 0.5f && front > 0.1f && centre < bestCentre)
                            {
                                heldCond = true; bestCentre = centre; heldKeyNow = charKey[k];
                                heldP = h; heldZ = focusZ; heldName = c.Name;
                                heldHandNow = hnd; heldRatioNow = zh > 0.05f ? focusZ / zh : 1f;   // (1.72 AF)
                            }
                        }
                        if (Set.DepthShown && facing >= 0.35f && faceIdx >= 0 && cands[faceIdx].InFrame && MathF.Abs(hx) < 0.6f && MathF.Abs(hy) < 0.7f
                            && !(speakerSettled && c.Name == i.Speaker) && h.Y > c.Pelvis.Y + 0.2f && zh < 0.85f * cands[faceIdx].Z - 0.1f
                            && HandSpeed(k) < 0.5f && NeedF(cands[faceIdx].F, focusZ, tanH, aspect) > MathF.Max(fNow, 1f)
                            && (!shownCond || focusZ < shownZ))
                        {
                            shownCond = true; shownP = h; shownZ = focusZ; shownName = c.Name;
                            shownKeyNow = charKey[k]; shownHandNow = hnd; shownRatioNow = zh > 0.05f ? focusZ / zh : 1f;   // (1.72 AF)
                        }
                    }
                }
                heldKeyFound = heldKeyNow;   // (1.72 AF)
                // what a character holds: not with another face in frame facing the camera
                if (heldCond)
                    for (var a = 0; a < nCand; a++)
                        if (cands[a].InFrame && cands[a].Facing >= 0.35f && cands[a].Score >= 0.3f && charKey[cands[a].Index] != heldKeyNow) { heldCond = false; break; }
            }
            if (Set.DepthObjects && cutDist > 0f)
            {
                var faceAt = false;
                for (var a = 0; a < nCand; a++) if (cands[a].InFrame && MathF.Abs(cands[a].Z - cutDist) / MathF.Max(cutDist, 0.3f) < OffFace) faceAt = true;
                // (review) with a face in frame that counts, only something in front of it: the cutscene's distance often sits a little off
                // the face it's meant for (why the 0.97 rule follows only its racks), and whatever stands there behind the face (a lamp,
                // a wall's edge) would take the focus from it
                for (var a = 0; a < nCand; a++) if (cands[a].InFrame && cands[a].Score >= 0.3f && cands[a].Z <= cutDist) faceAt = true;
                // something standing there: at most 40 % of the frame, not a band across it, its middle inside the inner part
                if (!faceAt && FindObject(map!, cutDist, out var n, out var cx, out var cy, out var oz, out var bw, out var bh))
                {
                    var share = n / (float)(map!.W * map.H);
                    if (share <= 0.4f && bw <= 0.6f * map.W && bh <= 0.8f * map.H && MathF.Abs(cx) < 0.7f && MathF.Abs(cy) < 0.75f)
                    {
                        ObjectTiles = n; ObjectDist = oz;
                        var place = MathF.Max(1f - 0.35f * cx * cx - 0.2f * cy * cy, 0.2f);
                        var objScore = MathF.Sqrt(Math.Clamp(share / 0.05f, 0.02f, 2f)) * place * 2.5f * (objOn ? 1.5f : 1f);
                        var faceScore = best >= 0 ? cands[best].Score : 0f;
                        var speakerFacing = false;
                        for (var a = 0; a < nCand; a++) if (cands[a].InFrame && cands[a].IsSpeaker && speakerSettled && cands[a].Facing >= 0.35f) speakerFacing = true;
                        if (objScore > faceScore && !speakerFacing)
                        {
                            objCond = true;
                            // where it is: the middle of its tiles at its distance, through the map's camera
                            objP = map.CamPos + oz * (map.Fwd + cx * map.TanX * map.Right + cy * map.TanY * map.Up);
                            objZ = MathF.Max(Vector3.Dot(objP - i.CamPos, fwd), 0.05f);
                        }
                    }
                }
            }
        }
        if (CutNow) { heldOn = shownOn = objOn = false; heldSince = shownSince = objSince = -1; }
        var fix32 = (fx & 32) != 0;
        if (fix32 && speakerSettled)
            for (var a = 0; a < nCand; a++)
                if (cands[a].InFrame && cands[a].IsSpeaker && cands[a].Facing >= 0.35f)
                {
                    // the speaker turned to the camera: what the depth showed ends now (no grace)
                    if (!heldCond && heldOn) { heldOn = false; heldSince = -1; }
                    if (!shownCond && shownOn) { shownOn = false; shownSince = -1; }
                    if (!objCond && objOn) { objOn = false; objSince = -1; }
                    break;
                }
        var wasHeld = heldOn; var wasShown = shownOn; var wasObj = objOn;
        // (1.72 AF) the longer end, but not when the one holding it is the speaker of the line (the speaker's own rule takes over as before)
        var holderSpeaks = speakerSettled && i.Speaker >= 0;
        Step(ref heldOn, ref heldSince, ref heldLost, heldCond, i.T, fix32 ? 0.5 : HeldStartSeconds, fix32 && !(holderSpeaks && heldName == i.Speaker) ? 0.8 : PointEndSeconds, firstMap);
        Step(ref shownOn, ref shownSince, ref shownLost, shownCond, i.T, fix32 ? 0.6 : PointStartSeconds, fix32 && !(holderSpeaks && shownName == i.Speaker) ? 0.8 : PointEndSeconds, false);
        Step(ref objOn, ref objSince, ref objLost, objCond, i.T, fix32 ? 0.7 : PointStartSeconds, fix32 ? 0.8 : PointEndSeconds, i.T - cutAt < 0.5 || best < 0);
        if ((fx & 4) != 0)
        {
            // what's held or shown: the hand it was found on, followed as it moves (its depth x the measured ratio, smoothed), also through the end's grace
            if (heldCond && heldKeyFound > 0)
            {
                if (!wasHeld || heldKeyFound != heldTrackKey || heldHandNow != heldTrackHand) { heldTrackKey = heldKeyFound; heldTrackHand = heldHandNow; heldRatio = heldRatioNow; }
                else heldRatio += (heldRatioNow - heldRatio) * 0.25f;
            }
            if (heldOn && FollowHand(chars, heldTrackKey, heldTrackHand, i.CamPos, fwd, out var hp, out var hz)) { heldP = hp; heldZ = hz * heldRatio; }
            if (shownCond && shownKeyNow > 0)
            {
                if (!wasShown || shownKeyNow != shownTrackKey || shownHandNow != shownTrackHand) { shownTrackKey = shownKeyNow; shownTrackHand = shownHandNow; shownRatio = shownRatioNow; }
                else shownRatio += (shownRatioNow - shownRatio) * 0.25f;
            }
            if (shownOn && FollowHand(chars, shownTrackKey, shownTrackHand, i.CamPos, fwd, out var sp2, out var sz2)) { shownP = sp2; shownZ = sz2 * shownRatio; }
            // the object: its place in the world, kept; a new reading moves it a little when it agrees (within 15 %), else not at all
            if (!objOn) objTrack = false;
            else
            {
                if (!objTrack) { objTrackP = objP; objTrack = true; objConfZ = MathF.Max(Vector3.Dot(objP - i.CamPos, fwd), 0.05f); }
                else if (objCond)
                {
                    var zp = Vector3.Dot(objTrackP - i.CamPos, fwd);
                    var zm = Vector3.Dot(objP - i.CamPos, fwd);
                    if (zp > 0.05f && MathF.Abs(zm - zp) <= 0.15f * zp) { objTrackP += (objP - objTrackP) * 0.15f; objConfZ = zp; }
                }
                // the kept place 1.5 x nearer or farther than where a reading last agreed with it (the camera flew up to it or past it, as in
                // 20261114-042713): a reading takes its place, else the object lets go now
                var zk = Vector3.Dot(objTrackP - i.CamPos, fwd);
                if (!(zk > objConfZ / 1.5f && zk < objConfZ * 1.5f))
                {
                    if (objCond) { objTrackP = objP; objConfZ = MathF.Max(Vector3.Dot(objP - i.CamPos, fwd), 0.05f); }
                    else { objOn = false; objSince = -1; objTrack = false; }
                }
                if (objTrack) { objP = objTrackP; objZ = MathF.Max(Vector3.Dot(objTrackP - i.CamPos, fwd), 0.05f); }
            }
        }
        var pointKind = heldOn ? 0 : shownOn ? 1 : objOn && actorIdx < 0 ? 2 : -1;

        // ---- (0.99) a rack along a row of faces, sometimes: once a shot, held to its end
        var rowNow = -1; var rowStart = false;
        if (CutNow || !Set.RowRack || actorIdx >= 0 || followAuth || pointKind >= 0 || i.T - lastTalkT < RowQuietSeconds) { rowKey = -1; rowAt = -1; }
        else if (rowKey > 0)
        {
            for (var a = 0; a < nCand; a++) if (cands[a].InFrame && charKey[cands[a].Index] == rowKey) rowNow = a;
            if (rowNow < 0) rowKey = -1;   // it left the frame
        }
        else if (chosen >= 0 && !hold && i.T - cutAt >= RowShotSeconds)
        {
            var other = second >= 0 && second != chosen ? second : best != chosen ? best : -1;
            if (rowShot != cutAt)
            {
                // the dice, once a shot (when it first allows a row)
                if (RowNext(chosen, lastHoldTwo ? other : -1, tanH, aspect) >= 0)
                {
                    rng ??= Set.Seed != 0 ? new Random(Set.Seed) : new Random();
                    rowShot = cutAt;
                    rowAt = rng.NextDouble() < Set.RowChance ? i.T + 0.3 + 0.9 * rng.NextDouble() : -1;
                }
            }
            else if (rowAt >= 0 && i.T >= rowAt)
            {
                rowAt = -1;
                var n = RowNext(chosen, lastHoldTwo ? other : -1, tanH, aspect);
                if (n >= 0) { rowKey = charKey[cands[n].Index]; rowNow = n; rowStart = true; RuleRowRacks++; }
            }
        }
        if (rowNow >= 0) { chosen = rowNow; hold = false; pendName = -1; }

        // ---- the target distance
        float target; Reason why;
        holdTwo = false;
        var needTwo = 0f;
        var eyeNeed = 0f;
        var snap = mapCut;                   // (0.97) a face after a stretch without one: jump to it, as at a cut ((0.99.1) and at the shot's first map, when it hides a face)
        var wasNoFace = authNoFace;
        authNoFace = false;
        if (best < 0 && haveCur && !CutNow && Valid && !mapCut) hold = true;   // nobody in frame mid-shot: hold too ((review) not a face the first map hid)
        // (review) a depth subject that ended with no face chosen: its distance held, as a face's that leaves (it used to jump to the
        // cutscene's own focus, or let go to the shader's own autofocus mid-shot), until a face, another depth subject or a cut
        if (CutNow || pointKind >= 0) pointHeld = false;
        else if (lastPointKind >= 0 && Valid && !followAuth) pointHeld = true;
        // ((review 2) and over a weak face, under 0.3, as when a face leaves: the 0.97 no-face rule counts it as none)
        if (pointHeld && (chosen < 0 || hold || cands[chosen].Score < 0.3f)) hold = true;
        var usedFollow = false; var usedChosen = false; var usedPoint = false;
        var authBranch = false;   // (1.72 AF) the cutscene's own focus (or its camera's target) with no face: the empty-air fix may move it
        if (followAuth && Valid && !CutNow)
        {
            usedFollow = true;
            // (0.97) the cutscene's own rack onto something that isn't a face (quicker in: the game is racking already)
            target = i.AuthFocus; why = Reason.AuthoredRack; SubjectName = -1; Score = 0f;
            Point = i.CamPos + fwd * target;
            if (!wasFollow) StartRack(i.T, target, 0.5f);
            RuleFollowFrames++;
        }
        else if (pointKind >= 0)
        {
            // (0.99.1) what the depth shows: a quick rack onto something held up, an ordinary one onto the rest
            usedPoint = true;
            target = MathF.Max(pointKind == 0 ? heldZ : pointKind == 1 ? shownZ : objZ, 0.05f);
            Point = pointKind == 0 ? heldP : pointKind == 1 ? shownP : objP;
            why = pointKind == 0 ? Reason.Held : pointKind == 1 ? Reason.Shown : Reason.Object;
            SubjectName = pointKind == 0 ? heldName : pointKind == 1 ? shownName : -1; Score = 0f;
            haveCur = false;   // (back to a face afterwards: a new subject, racked to)
            // (1.72 AF, CalmDepthFollow) a new holder, or the point moving 15 % at once: a quick rack, not a jump
            var holderNow = pointKind == 0 ? heldName : pointKind == 1 ? shownName : -2;
            if ((fx & 4) != 0 && !CutNow && pointKind == lastPointKind && Valid
                && (holderNow != lastHolder || MathF.Abs(MathF.Log(target / MathF.Max(lastPointTarget, 0.05f))) > 0.15f))
                StartRack(i.T, target, 0.75f);
            lastHolder = holderNow; lastPointTarget = target;
            if (!CutNow && pointKind != lastPointKind)
            {
                // (review) at the shot's first map, or after nothing was chosen: jump there, as at a cut (it racked in from wherever the
                // focus was before, even the last shot's distance)
                if (firstMap || !lastValid) snap = true;
                else StartRack(i.T, target, pointKind == 1 ? 0.75f : 1f);
            }
            if (Set.CloseUps) eyeNeed = MathF.Max(NeedF(target, target - 0.015f, tanH, aspect), NeedF(target, target + 0.015f, tanH, aspect));
            if (pointKind == 0) RuleHeldFrames++; else if (pointKind == 1) RuleShownFrames++; else RuleObjectFrames++;
        }
        else if (hold && Valid && !CutNow && Set.AuthoredWhenNoFace && authOk && (best < 0 || cands[best].Score < 0.3f))
        {
            // (0.97) no face worth focusing on: the cutscene's own focus instead of the last face's distance (the subject is
            // still remembered, so its coming back is no new subject)
            target = i.AuthFocus; why = Reason.Authored; SubjectName = -1; Score = 0f;
            Point = i.CamPos + fwd * target;
            if (!wasNoFace) StartRack(i.T, target);
            authNoFace = true;
            RuleNoFaceFrames++;
            authBranch = true;   // (1.72 AF)
        }
        else if (hold && Valid && !CutNow)
        {
            target = TargetFocus; why = Why;
            needTwo = lastHoldTwo ? fTarget : 0f; holdTwo = lastHoldTwo;
            eyeNeed = lastEyeNeed;   // (0.99) as it was
        }
        else if (chosen >= 0)
        {
            usedChosen = true;
            ref var d = ref cands[chosen];
            ref readonly var c = ref chars[d.Index];
            // (0.97) back from the cutscene's own focus (a rack followed, or no face) counts as a new subject too
            var changed = !haveCur || !IsCur(c) || wasFollow || wasNoFace || offSubject;   // (review) also after a plain hold that followed a rule
            pointHeld = false;
            curName = c.Name; curRoot = c.Root; haveCur = true;
            target = d.F;
            Point = d.P;
            SubjectName = c.Name;
            why = chosen == rowNow ? Reason.RowRack : chosen == actorIdx ? Reason.Actor : chosen == ots ? Reason.Listener : d.IsSpeaker && speakerSettled ? Reason.Speaker
                : hintBoost && MathF.Abs(d.Z - hintDist) / MathF.Max(hintDist, 0.3f) < hintWin ? Reason.Hint : Reason.Face;
            Score = d.Score;
            if (changed) lastChangeT = i.T;   // (1.72 AF)
            if (changed && !CutNow)
            {
                // (0.97) after a stretch without a face (or with nothing chosen at all), snap to it
                if (Set.SnapAfterNoFace && (!lastValid || i.T - lastFaceT >= NoFaceSnapSeconds)) { snap = true; RuleSnaps++; }
                // (0.97) quicker onto the face a swing lands on; (0.99) slowly along a row, a little quicker onto whoever acts
                else StartRack(i.T, target, rowStart ? RowRackScale : actorIdx >= 0 ? 0.75f : swinging ? 0.5f : 1f);
            }

            // two faces in one aperture? (not while focus is on whoever acts or along a row)
            var other = second >= 0 && second != chosen ? second : best != chosen ? best : -1;
            if (other >= 0 && chars[cands[other].Index].Name == c.Name) other = -1;   // two copies of one character
            if (Set.FHoldTwo > 0f && other >= 0 && actorIdx < 0 && rowNow < 0
                && cands[other].Score >= 0.7f * d.Score && cands[other].Facing > 0f && d.Facing > 0f)
            {
                var zn = MathF.Min(d.F, cands[other].F); var zf = MathF.Max(d.F, cands[other].F);
                var s = 2f * zn * zf / (zn + zf);
                var need = NeedF(s, zf, tanH, aspect);
                if (need <= Set.FHoldTwo)
                {
                    target = s; holdTwo = true; why = Reason.TwoFaces; needTwo = need;
                    // (0.99) both eyes' zones
                    if (Set.CloseUps)
                    {
                        var zone = MathF.Max(d.Zone, cands[other].Zone);
                        eyeNeed = MathF.Max(NeedF(s, zn - zone, tanH, aspect), NeedF(s, zf + zone, tanH, aspect));
                    }
                }
            }
            if (!holdTwo && Set.CloseUps) eyeNeed = MathF.Max(NeedF(target, target - d.Zone, tanH, aspect), NeedF(target, target + d.Zone, tanH, aspect));
            if (holdTwo != lastHoldTwo && !changed && !CutNow) StartRack(i.T, target);
        }
        else if (authHint || (i.Authored && i.DofOn && i.AuthFocus > 0.1f && !at5))
        {
            target = authHint ? hintDist : i.AuthFocus; why = Reason.Authored; haveCur = false; SubjectName = -1;
            Point = i.CamPos + fwd * target; Score = 0f;
            if (!CutNow && lastPointKind >= 0) StartRack(i.T, target);   // (review) from a depth subject: racked there, not jumped
            authBranch = true;   // (1.72 AF)
        }
        else
        {
            Valid = false; Why = Reason.None; haveCur = false; SubjectName = -1; Shot = 0; started = true; nCand = 0; shotNow = 0;
            TargetFocus = 0f; lastT = i.T; lastHoldTwo = false;
            CalmBits = fx;   // (1.72 AF)
            lastValid = false; offSubject = false;
            lastEyeNeed = 0f; EyeF = 0f; EyeBinds = false; Stops = 0f; lastPointKind = -1;
            return;
        }
        // (1.72 AF) the cutscene's own focus on empty air (nothing in the inner frame within its sharp zone): the compact surface nearest the
        // frame's middle instead, kept in its place in the world for the shot while that focus would still be on nothing
        if ((fx & 128) != 0 && authBranch && mapOk)
        {
            var orig = target; var fn = fNow > 0f ? fNow : Set.FWide;
            var empty = NothingSharp(map!, orig, fn, tanH, aspect);
            if (empty && aimObjOn && aimObjShot == cutAt)
            {
                var z = Vector3.Dot(aimObjP - i.CamPos, fwd);
                if (z > 0.05f) { target = z; Point = aimObjP; calmAimActed = true; }
                else aimObjOn = false;
            }
            else if (empty && AimSurface(map!, out var ap))
            {
                var z = Vector3.Dot(ap - i.CamPos, fwd);
                if (z > 0.05f)
                {
                    aimObjOn = true; aimObjShot = cutAt; aimObjP = ap; target = z; Point = ap; calmAimActed = true;
                    if (!CutNow) { if (firstMap || !lastValid) snap = true; else StartRack(i.T, target); }
                }
            }
            else if (!empty && aimObjOn) { aimObjOn = false; if (!CutNow) StartRack(i.T, orig); }   // its own focus has something again: back to it
        }
        else if (aimObjOn && (CutNow || !authBranch)) aimObjOn = false;
        if ((fx & 8) != 0 && snap && !CutNow && lastValid && inv > 0f && i.T - cutAt > 0.5) { snap = false; StartRack(i.T, target, 0.4f); }
        TargetFocus = target;
        eyeNeed = MathF.Min(eyeNeed, FMaxEye);
        lastEyeNeed = eyeNeed;
        // (review) the output off the subject for the cutscene's own focus, through any plain hold after it, until a face is chosen
        // ((0.99.1) and for what the depth shows)
        if (usedFollow || authNoFace || usedPoint) offSubject = true; else if (usedChosen) offSubject = false;
        // (0.97) a face worth focusing on was here (or the cutscene's own rack was followed): no stretch without one
        if (usedChosen || usedFollow || usedPoint || (best >= 0 && cands[best].Score >= 0.3f)) lastFaceT = i.T;
        lastPointKind = usedPoint ? pointKind : -1;

        // ---- the shot's size and its f-number (set at a cut; a change mid-shot must hold for a second)
        var shot = usedPoint ? ShotOf(0.22f / (2f * target * tanH))   // (0.99.1: the size a face would have there)
            : hold || usedFollow ? (shotNow > 0 ? shotNow : 4) : chosen >= 0 ? ShotOf(cands[chosen].FaceFrac) : 4;
        if (CutNow || snap || shotNow == 0 || i.T - cutAt < 0.3) { shotNow = shot; shotPend = shot; }
        else if (shot != shotNow)
        {
            if (shot != shotPend) { shotPend = shot; shotPendSince = i.T; }
            else if (i.T - shotPendSince >= 1.0) shotNow = shot;
        }
        else shotPend = shot;
        Shot = shotNow;
        var fShot = shotNow switch { 1 => Set.FClose, 2 => Set.FMedium, 3 => Set.FFull, _ => Set.FWide };
        FShot = fShot;

        // ---- (0.99) the f-stop's freedom: this scene's offset, the night, and the shot (busy, people running, a fast camera)
        var stops = 0f;
        if (Set.Freedom > 0f)
        {
            var ctx = 0f;
            var busy = 0; var bestScore = best >= 0 ? cands[best].Score : 0f; var run = 0f;
            for (var a = 0; a < nCand; a++)
            {
                ref var d = ref cands[a];
                if (!d.InFrame) continue;
                if (d.Score >= 0.25f * bestScore && d.FaceFrac >= 0.02f) busy++;
                if (d.Score >= 0.1f && d.Index < charSlot.Length && charSlot[d.Index] >= 0) run = MathF.Max(run, tracks[charSlot[d.Index]].Loco);
            }
            if (busy >= 3) ctx += MathF.Min(busy - 2, 3) / 3f;
            ctx += 0.5f * SmoothStep(1.2f, 3f, run);
            ctx += 0.5f * MathF.Max(SmoothStep(1.5f, 5f, camSpeed), SmoothStep(25f, 80f, camTurn));
            // the shot's part is set at the cut (its first 0.3 s); mid-shot a change must hold for a second
            if (CutNow || snap || i.T - cutAt < 0.3) { ctxNow = ctx; ctxPendSince = -1; }
            else if (MathF.Abs(ctx - ctxNow) >= 1f / 6f)
            {
                if (ctxPendSince < 0) ctxPendSince = i.T;
                else if (i.T - ctxPendSince >= 1.0) { ctxNow = ctx; ctxPendSince = -1; }
            }
            else ctxPendSince = -1;
            stops = Math.Clamp(SceneStopsNow - 0.5f * Math.Clamp(i.Night, 0f, 1f) + ctxNow, -Set.Freedom, Set.Freedom);
        }
        Stops = stops;
        var fBase = stops != 0f ? fShot * MathF.Pow(2f, 0.5f * stops) : fShot;
        fTarget = holdTwo ? MathF.Max(fBase, needTwo) : fBase;
        // (0.99) the eye's need, beyond the settings and the freedom
        var eyeBinds = eyeNeed > fTarget;
        if (eyeBinds) { fTarget = eyeNeed; RuleEyeFrames++; }
        EyeF = eyeNeed; EyeBinds = eyeBinds;
        var dt = (float)Math.Clamp(i.T - lastT, 0.0, 0.25);
        if (CutNow || snap || fNow <= 0f) fNow = fTarget;
        else if ((fx & 16) != 0 && !(why == Reason.Speaker && eyeBinds && fTarget > fNow))
        {
            // (1.72 AF) one easing pace and at most 1.5 stops a second mid-shot (the speaker's eyes, when they need it, stopped down as before: 0.2 s)
            var step = (MathF.Log(fTarget) - MathF.Log(fNow)) * (1f - MathF.Exp(-dt / 0.6f));
            var lim = 0.5f * MathF.Log(2f) * 1.5f * dt;
            fNow = MathF.Exp(MathF.Log(fNow) + Math.Clamp(step, -lim, lim));
        }
        else fNow = MathF.Exp(MathF.Log(fNow) + (MathF.Log(fTarget) - MathF.Log(fNow)) * (1f - MathF.Exp(-dt / (eyeBinds && fTarget > fNow ? 0.2f : 0.6f))));
        FNumber = fNow;

        // ---- the pull
        var invT = 1f / MathF.Max(target, 0.05f);
        if (CutNow || snap || inv <= 0f) { inv = invT; rackStart = -1e9; }
        else
        {
            var p = (float)Math.Clamp((i.T - rackStart) / rackDur, 0.0, 1.0);
            var e = p * p * p * (p * (p * 6f - 15f) + 10f);   // smootherstep
            inv = rackFrom + (invT - rackFrom) * e;
        }
        Focus = 1f / inv;
        Why = why;
        CalmBits = fx | (calmAimActed ? 256 : 0);   // (1.72 AF)
        lastHoldTwo = holdTwo;
        lastT = i.T;
        Valid = true;
        lastValid = true;
        started = true;
    }

    // (0.99) a place's own draw for the freedom's offset (remembered for this cutscene, the last 8 places)
    private void NewPlace(Vector3 at)
    {
        rng ??= Set.Seed != 0 ? new Random(Set.Seed) : new Random();
        sceneDraw = rng.NextSingle() * 2f - 1f;
        Scenes++;
        var slot = nPlaces < placeAt.Length ? nPlaces++ : placeNext++ % placeAt.Length;
        placeAt[slot] = at; placeDraw[slot] = sceneDraw;
    }

    // (0.99) the characters' tracks, matched frame to frame (by the object's index, else by name and the nearest place within
    // a metre): the hands' and head's speed against the body (a pose that jumps 25 cm in a frame is a new animation, not a
    // movement; nothing is measured across a cut), smoothed over a quarter second, less the arm swing of walking
    private void UpdateTracks(in Input i, ReadOnlySpan<FocusChar> chars)
    {
        frameNo++;
        for (var t = 0; t < nTracks; t++)
            if (!(i.T - tracks[t].T <= 2.0) || i.T < tracks[t].T) { tracks[t] = tracks[--nTracks]; t--; }
        Array.Clear(CharAct);
        var n = Math.Min(chars.Length, charKey.Length);
        for (var k = n; k < charKey.Length; k++) { charKey[k] = 0; charSlot[k] = -1; }
        for (var k = 0; k < n; k++)
        {
            ref readonly var c = ref chars[k];
            var slot = -1; var bestD = float.MaxValue;
            for (var t = 0; t < nTracks; t++)
            {
                ref var tr = ref tracks[t];
                if (tr.Seen == frameNo) continue;
                var dd = Vector3.DistanceSquared(tr.Root, c.Root);
                if (c.Id > 0) { if (tr.Id != c.Id) continue; dd = 0f; }
                else if (tr.Id > 0 || tr.Name != c.Name || dd > 1f) continue;
                if (dd < bestD) { bestD = dd; slot = t; }
            }
            if (slot < 0)
            {
                if (nTracks < tracks.Length) slot = nTracks++;
                else { slot = 0; for (var t = 1; t < nTracks; t++) if (tracks[t].T < tracks[slot].T) slot = t; }
                tracks[slot] = new Track { Key = nextKey++, T = double.NaN };
                if (nextKey > 1 << 30) nextKey = 1;
            }
            ref var r = ref tracks[slot];
            r.Seen = frameNo;
            charKey[k] = r.Key; charSlot[k] = slot;
            var body = (c.Flags & 2) != 0;
            var dt = i.T - r.T;
            if (dt > 0 && dt <= 0.25)
            {
                var both = body && r.Body;
                var moved = Vector3.Distance(both ? r.Pelvis : r.Root, both ? c.Pelvis : c.Root);
                if (moved >= 1f) r.Loco = 0f;   // put somewhere else (as at a cut): no speed carried over
                if (!i.Cut)
                {
                    if (moved < 1f) r.Loco += (moved / (float)dt - r.Loco) * (1f - MathF.Exp(-(float)dt / 0.4f));
                    if (both)
                    {
                        var dl = Vector3.Distance(c.HandL, r.HandL); var dr = Vector3.Distance(c.HandR, r.HandR); var dh = Vector3.Distance(c.HeadB, r.HeadB);
                        // (0.99.1) the hands' speed in the world (for something held still)
                        var dw = MathF.Max(Vector3.Distance(c.HandWL, r.HandWL), Vector3.Distance(c.HandWR, r.HandWR));
                        if (dw < 0.5f) r.HandSpeed += (dw / (float)dt - r.HandSpeed) * (1f - MathF.Exp(-(float)dt / 0.2f));
                        if (dl < 0.25f && dr < 0.25f && dh < 0.25f)
                        {
                            // (at most 4 m/s a frame: a smaller jump of the pose fades without taking the focus)
                            var raw = MathF.Min(MathF.Max(MathF.Max(dl, dr), HeadWeight * dh) / (float)dt, 4f);
                            r.Act += (raw - r.Act) * (1f - MathF.Exp(-(float)dt / 0.25f));
                            r.HaveAct = true;
                        }
                    }
                }
            }
            else { r.Act = 0f; r.Loco = 0f; r.HaveAct = false; r.HandSpeed = 0f; }   // new, or back after a gap: start again
            r.T = i.T; r.Root = c.Root; r.Body = body; r.Name = c.Name; r.Id = c.Id;
            if (body) { r.Pelvis = c.Pelvis; r.HandL = c.HandL; r.HandR = c.HandR; r.HeadB = c.HeadB; r.HandWL = c.HandWL; r.HandWR = c.HandWR; }
            if (r.HaveAct && body) CharAct[k] = MathF.Max(0f, r.Act - WalkAllowance * r.Loco);
        }
    }

    // (0.99) the row: the faces in frame that can be in it (seen: score 0.12 or more, facing -0.3 or more; no mounts, minions or
    // ornaments) sorted by distance, in groups where neighbours are clearly apart at the f-stop in use; 3 groups or more. The
    // next face along it from the one in focus (and the other face held with it): the best of the next group farther, else
    // the next nearer. -1 none.
    private int RowNext(int cur, int other, float tanH, float aspect)
    {
        var n = 0;
        for (var a = 0; a < nCand; a++)
        {
            ref var d = ref cands[a];
            if (!d.InFrame || d.Score < 0.12f || d.Facing < -0.3f) continue;
            if ((uint)d.Index < (uint)charKey.Length && charKey[d.Index] <= 0) continue;
            rowIdx[n++] = a;
        }
        if (n < 3 || fNow <= 0f) return -1;
        for (var j = 1; j < n; j++)
        {
            var x = rowIdx[j]; var m = j - 1;
            while (m >= 0 && cands[rowIdx[m]].F > cands[x].F) { rowIdx[m + 1] = rowIdx[m]; m--; }
            rowIdx[m + 1] = x;
        }
        var groups = 1; rowGrp[0] = 0;
        for (var j = 1; j < n; j++)
        {
            var za = cands[rowIdx[j - 1]].F; var zb = cands[rowIdx[j]].F;
            var apart = MathF.Min(NeedF(za, zb, tanH, aspect), NeedF(zb, za, tanH, aspect)) >= RowApart * fNow;
            if (apart) groups++;
            rowGrp[j] = groups - 1;
        }
        if (groups < 3) return -1;
        int gc = -1, go = -1;
        for (var j = 0; j < n; j++) { if (rowIdx[j] == cur) gc = rowGrp[j]; if (rowIdx[j] == other) go = rowGrp[j]; }
        if (gc < 0) return -1;
        var lo = go >= 0 ? Math.Min(gc, go) : gc; var hi = go >= 0 ? Math.Max(gc, go) : gc;
        var gn = hi + 1 < groups ? hi + 1 : lo - 1;
        if (gn < 0) return -1;
        var pick = -1;
        for (var j = 0; j < n; j++) if (rowGrp[j] == gn && (pick < 0 || cands[rowIdx[j]].Score > cands[pick].Score)) pick = rowIdx[j];
        return pick;
    }

    // (0.99.1) something standing at the cutscene's distance: the tiles whose nearest surface is within 12 % of it and that stand up
    // (the tile above or below is at it too: a table top or a floor seen low, which recedes row by row, isn't), the biggest
    // patch of them (side by side), and its middle (-1..1), its distance (the tiles' nearest, averaged) and its size (tiles)
    private readonly bool[] objBand = new bool[64 * 64];
    private readonly int[] objStack = new int[64 * 64], objLabel = new int[64 * 64];
    private bool FindObject(DepthMap map, float dist, out int n, out float cx, out float cy, out float oz, out int bw, out int bh)
    {
        n = 0; cx = cy = oz = 0f; bw = bh = 0;
        var w = map.W; var h = map.H; var count = w * h;
        if (count > objBand.Length) return false;
        for (var t = 0; t < count; t++)
        {
            var mn = map.Min[t];
            objBand[t] = mn > 0f && MathF.Abs(mn - dist) <= ObjectBand * dist;
        }
        // standing: the tile above or below it carries on at about its depth (a surface facing the camera within ~58 degrees of head-on);
        // a table top or the floor seen at a low angle changes much faster from row to row and is left out (it used to count when two of
        // its rows fell in the band: a band across the frame, the object merged into it and lost)
        var cont = StandingSlope * 2f * MathF.Atan(map.TanY) / h;
        for (var t = 0; t < count; t++)
        {
            objLabel[t] = 0;
            if (!objBand[t]) continue;
            var y = t / w; var z0 = map.Min[t]; var tol = cont * z0;
            var standing = (y > 0 && map.Min[t - w] > 0f && MathF.Abs(map.Min[t - w] - z0) <= tol)
                           || (y < h - 1 && map.Min[t + w] > 0f && MathF.Abs(map.Min[t + w] - z0) <= tol);
            if (!standing) objLabel[t] = -1;   // (lying: left out)
        }
        var label = 0; var bestScore = 0f;
        for (var t0 = 0; t0 < count; t0++)
        {
            if (!objBand[t0] || objLabel[t0] != 0) continue;
            label++;
            int sp = 0, m = 0, xMin = w, xMax = -1, yMin = h, yMax = -1;
            float sx = 0f, sy = 0f, sz = 0f;
            objStack[sp++] = t0; objLabel[t0] = label;
            while (sp > 0)
            {
                var t = objStack[--sp];
                m++;
                var q = map.Ndc(t);
                sx += q.X; sy += q.Y; sz += map.Min[t];
                int x = t % w, y = t / w;
                if (x < xMin) xMin = x; if (x > xMax) xMax = x; if (y < yMin) yMin = y; if (y > yMax) yMax = y;
                for (var e = 0; e < 4; e++)
                {
                    var nx = x + (e == 0 ? -1 : e == 1 ? 1 : 0); var ny = y + (e == 2 ? -1 : e == 3 ? 1 : 0);
                    if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                    var u = ny * w + nx;
                    if (!objBand[u] || objLabel[u] != 0) continue;
                    objLabel[u] = label; objStack[sp++] = u;
                }
            }
            if (m < 2) continue;
            var mx = sx / m; var my = sy / m;
            var score = m * MathF.Max(1f - 0.35f * mx * mx - 0.2f * my * my, 0.2f);
            if (score > bestScore) { bestScore = score; n = m; cx = mx; cy = my; oz = sz / m; bw = xMax - xMin + 1; bh = yMax - yMin + 1; }
        }
        return n >= 2;
    }

    // (0.99.1) a condition's state: on after it has held `start` (at once with `now`), off once it has failed for `end`
    private static void Step(ref bool on, ref double since, ref double lost, bool cond, double t, double start, double end, bool now)
    {
        if (!on)
        {
            if (cond) { if (since < 0) since = t; if (now || t - since >= start) { on = true; lost = -1; } }
            else since = -1;
        }
        else if (cond) lost = -1;
        else
        {
            if (lost < 0) lost = t;
            if (t - lost >= end) { on = false; since = -1; }
        }
    }

    // (1.72 AF) the depth map's surfaces (made once a map, only when a fix asks): tiles joined where neighbours' nearest surfaces differ by
    // under 6 %; each one's size, middle (-1..1), bounds, mean depth and how far it stands in front of what surrounds it (the median depth of
    // its border, nothing drawn as 1000 m). Compact, as in the study (scripts/objects.py): 3 tiles to 35 % of the frame, 25 % or more in front
    // of its border, not a band across the frame, its middle inside.
    private struct Surface { public int N, W, H; public float Z, Cx, Cy, Stand; public bool Compact; }
    private readonly Surface[] surfaces = new Surface[64 * 64];
    private int nSurfaces; private uint surfMap; private bool surfDone; private Vector3 surfCam;
    private readonly int[] surfLabel = new int[64 * 64], surfStack = new int[64 * 64], surfTiles = new int[64 * 64];
    private readonly float[] surfBorder = new float[4 * 64 * 64];
    private void Surfaces(DepthMap map)
    {
        if (surfDone && surfMap == map.Number && surfCam == map.CamPos) return;
        surfDone = true; surfMap = map.Number; surfCam = map.CamPos; nSurfaces = 0;
        var nextLab = 0;
        int w = map.W, h = map.H, count = w * h;
        if (count > surfLabel.Length) return;
        Array.Fill(surfLabel, -1, 0, count);
        const float tol = 0.06f;
        for (var t0 = 0; t0 < count; t0++)
        {
            if (surfLabel[t0] >= 0 || !(map.Min[t0] > 0f)) continue;
            var lab = nextLab++; int sp = 0, m = 0, nb = 0, xMin = w, xMax = -1, yMin = h, yMax = -1; float sx = 0f, sy = 0f, slz = 0f;
            surfStack[sp++] = t0; surfLabel[t0] = lab;
            while (sp > 0)
            {
                var t = surfStack[--sp]; surfTiles[m++] = t;
                int x = t % w, y = t / w;
                var lz = MathF.Log(map.Min[t]);
                var q = map.Ndc(t); sx += q.X; sy += q.Y; slz += lz;
                if (x < xMin) xMin = x; if (x > xMax) xMax = x; if (y < yMin) yMin = y; if (y > yMax) yMax = y;
                for (var e = 0; e < 4; e++)
                {
                    int nx = x + (e == 0 ? -1 : e == 1 ? 1 : 0), ny = y + (e == 2 ? -1 : e == 3 ? 1 : 0);
                    if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                    var u = ny * w + nx;
                    if (surfLabel[u] >= 0) continue;
                    var zu = map.Min[u];
                    if (zu > 0f && MathF.Abs(MathF.Log(zu) - lz) < tol) { surfLabel[u] = lab; surfStack[sp++] = u; }
                }
            }
            if (m < 3) continue;   // a speck (its tiles keep their label, as the study's)
            // its border: each of its tiles' neighbours outside it (once per edge, as the study counts them; nothing drawn as 1000 m)
            for (var j = 0; j < m; j++)
            {
                var t = surfTiles[j]; int x = t % w, y = t / w;
                for (var e = 0; e < 4; e++)
                {
                    int nx = x + (e == 0 ? -1 : e == 1 ? 1 : 0), ny = y + (e == 2 ? -1 : e == 3 ? 1 : 0);
                    if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                    var u = ny * w + nx;
                    if (surfLabel[u] == lab || nb >= surfBorder.Length) continue;
                    var zu = map.Min[u];
                    surfBorder[nb++] = zu > 0f ? MathF.Log(zu) : MathF.Log(1000f);
                }
            }
            var stand = 1f;
            if (nb > 0) { Array.Sort(surfBorder, 0, nb); stand = MathF.Exp((nb % 2 == 1 ? surfBorder[nb / 2] : 0.5f * (surfBorder[nb / 2 - 1] + surfBorder[nb / 2])) - slz / m); }
            int bw = xMax - xMin + 1, bh = yMax - yMin + 1;
            float cx = sx / m, cy = sy / m;
            ref var r = ref surfaces[nSurfaces++];
            r = new Surface { N = m, W = bw, H = bh, Z = MathF.Exp(slz / m), Cx = cx, Cy = cy, Stand = stand };
            r.Compact = m <= 0.35f * count && stand >= 1.25f && bw <= 0.6f * w && bh <= 0.85f * h && MathF.Abs(cx) < 0.85f && MathF.Abs(cy) < 0.9f
                && !(xMin == 0 && xMax == w - 1);
            if (nSurfaces >= surfaces.Length) break;
        }
    }

    // (1.72 AF) nothing in the inner frame (|x|, |y| < 0.85) within the zone that stays under 3 px of blur on a 3440 px picture at s and n
    private bool NothingSharp(DepthMap map, float s, float n, float tanH, float aspect)
    {
        var fl = 0.5f * Set.SensorMm / (tanH * aspect) / 1000f;
        var sm = MathF.Max(s, fl * 1.02f);
        var k = 3f * (Set.SensorMm / 1000f) / 3440f * MathF.Max(n, 0.7f) * (sm - fl) / (fl * fl);
        var lo = sm / (1f + k); var hi = k < 1f ? sm / (1f - k) : float.MaxValue;
        var count = map.W * map.H;
        for (var t = 0; t < count; t++)
        {
            var z = map.Min[t];
            if (!(z >= lo && z <= hi)) continue;
            var q = map.Ndc(t);
            if (MathF.Abs(q.X) < 0.85f && MathF.Abs(q.Y) < 0.85f) return false;
        }
        return true;
    }

    // (1.72 AF) the compact surface nearest the frame's middle (within 0.5 of it), as a point in the world
    private bool AimSurface(DepthMap map, out Vector3 p)
    {
        p = default;
        Surfaces(map);
        var best = -1; var bd = 0.5f;
        for (var r = 0; r < nSurfaces; r++)
        {
            if (!surfaces[r].Compact) continue;
            var dd = MathF.Sqrt(surfaces[r].Cx * surfaces[r].Cx + surfaces[r].Cy * surfaces[r].Cy);
            if (dd < bd) { bd = dd; best = r; }
        }
        if (best < 0) return false;
        ref readonly var b = ref surfaces[best];
        p = map.CamPos + b.Z * (map.Fwd + b.Cx * map.TanX * map.Right + b.Cy * map.TanY * map.Up);
        return true;
    }

    // (1.72 AF, CalmWinner) the speaker of a new line (its first 1.5 s), settled, in frame and facing the camera: no challenger's wait (later in the
    // line the usual 0.4 s, so a speaker turning to and from the camera doesn't flick the focus to and fro)
    private bool SpeakerNow(int a, bool speakerSettled, double t) => (fx & 2) != 0 && a >= 0 && cands[a].IsSpeaker && speakerSettled && t - lineSince <= 1.5
        && cands[a].InFrame && cands[a].Facing >= 0.35f;

    // (1.72 AF) a character's hand (by its track key; 0 left, 1 right) and its depth along the view
    private bool FollowHand(ReadOnlySpan<FocusChar> chars, int key, int hand, Vector3 cam, Vector3 fwd, out Vector3 p, out float z)
    {
        p = default; z = 0f;
        if (key <= 0 || hand < 0) return false;
        for (var k = 0; k < chars.Length && k < charKey.Length; k++)
        {
            if (charKey[k] != key || (chars[k].Flags & 2) == 0) continue;
            p = hand == 0 ? chars[k].HandWL : chars[k].HandWR;
            z = Vector3.Dot(p - cam, fwd);
            return z > 0.05f;
        }
        return false;
    }

    // (0.99.1) an input character's hands' speed in the world (smoothed; 99 unknown)
    private float HandSpeed(int k) => k < charSlot.Length && charSlot[k] >= 0 ? tracks[charSlot[k]].HandSpeed : 99f;

    private void StartRack(double t, float target, float scale = 1f)
    {
        rackFrom = inv > 0f ? inv : 1f / target;
        var from = 1f / MathF.Max(rackFrom, 1e-4f);
        var moved = MathF.Abs(MathF.Log(MathF.Max(target, 0.05f) / MathF.Max(from, 0.05f)));
        rackDur = Set.RackSeconds * scale * Math.Clamp(0.5f + 0.6f * moved, 0.5f, 1.8f);
        // (1.72 AF, CalmRackLength) a rack that throws the old subject far out of focus takes longer: at most 150 px of blur a second at
        // its fastest, 1.6 s at most
        if ((fx & 64) != 0 && fNow > 0f)
        {
            var fl = 0.5f * Set.SensorMm / (tanHNow * aspectNow) / 1000f;
            var s = MathF.Max(target, fl * 1.05f); var zf = MathF.Max(from, 0.05f);
            var px = fl * fl * MathF.Abs(zf - s) / (zf * (s - fl)) / fNow / (Set.SensorMm / 1000f) * 3440f;
            rackDur = MathF.Max(rackDur, MathF.Min(1.875f * px / 150f, 1.6f));
        }
        rackStart = t;
    }

    private bool IsCur(in FocusChar c) => c.Name == curName && Vector3.Distance(c.Root, curRoot) < 1.5f;

    // the names table's index of "" (unnamed extras; FocusScene puts it first)
    public int EmptyName = 0;
    private bool NameEmpty(in FocusChar c, in Input i) => EmptyName >= 0 && c.Name == EmptyName;

    private static float Facing(float f)
    {
        // 1 facing the camera .. 0.15 turned away
        if (f >= 0.5f) return 1f;
        if (f >= 0.2f) return 0.8f + (f - 0.2f) / 0.3f * 0.2f;
        if (f >= -0.3f) return 0.4f + (f + 0.3f) / 0.5f * 0.4f;
        return 0.15f + (f + 1f) / 0.7f * 0.25f;
    }

    private static float SmoothStep(float a, float b, float x)
    {
        var t = Math.Clamp((x - a) / (b - a), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static int ShotOf(float faceFrac) => faceFrac >= 0.14f ? 1 : faceFrac >= 0.06f ? 2 : faceFrac >= 0.03f ? 3 : 4;

    // the f-number that keeps a point at zf acceptably sharp (circle of confusion 1/1500 of the sensor width) when focused at s
    private float NeedF(float s, float zf, float tanH, float aspect)
    {
        var flMm = 0.5f * Set.SensorMm / (tanH * aspect);
        var fl = flMm / 1000f;
        var c = Set.SensorMm / 1500f / 1000f;
        if (s <= fl * 1.01f) return 99f;
        var blur = fl * fl * MathF.Abs(zf - s) / (zf * (s - fl));   // x 1/N
        return blur / c;
    }

    public static string Describe(Reason r) => r switch
    {
        Reason.Speaker => "the speaker",
        Reason.Listener => "the listener (over the shoulder)",
        Reason.Face => "the strongest face in frame",
        Reason.TwoFaces => "two faces held in one aperture",
        Reason.Authored => "the cutscene's own focus (no face to put it on)",
        Reason.AuthoredRack => "the cutscene's own rack onto something that isn't a face",
        Reason.Hint => "the face the cutscene's own focus is on",
        Reason.Actor => "whoever acts (moving clearly more than the others)",
        Reason.RowRack => "the next face along a row (an occasional rack)",
        Reason.Object => "an object at the cutscene's own distance",
        Reason.Held => "what a character is holding",
        Reason.Shown => "an object held up to the camera",
        _ => "nothing (the shader's own autofocus)",
    };
}
