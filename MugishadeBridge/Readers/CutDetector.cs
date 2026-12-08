using System.Numerics;

namespace Lightwarden;

// (plugin 0.97) Camera cut detection, moved out of Plugin.cs so the focus clips can replay it (no game types here). A cut is a
// sudden jump between two frames in the camera's position (0.5 m), direction (12°) or field of view (1.5°), as since the DoF
// Bridge days. New, "Fast swings and zooms aren't cuts" (on by default): a jump that carries on the camera's own motion is a
// camera move, not a cut. The last frame's step (its move, its turn about the same axis, its zoom) carried on once more, and
// the last two frames' steps carried on with their change (for a move speeding up or slowing down), predict this frame; it
// counts as a cut only where it lands more than those same amounts from the nearer prediction, and by more than half its own
// step (so a fast move that's merely uneven isn't one). Steps per frame, not per second: in the clips the camera's steps
// follow the game's frames, not the plugin's clock (a zoom's rate per second swung 1.6-2x from frame to frame while its
// steps didn't). A whip pan, a fast dolly or a fast zoom used to count every frame of it as a cut (in the user's 2026-10-30
// clips a 0.1 s zoom counted 4 times), so the autofocus jumped instead of racking, Lightwarden Motion Blur dropped its blur on
// those frames and the camera's exposure settled as at a new shot. A cut's own jump is kept as a step too, so a camera moving
// fast in the shot it cuts to counts at most once more, on the frame after the cut.
// (plugin 1.27.2) Finer floors in cutscenes: 0.25 m, 5° and 1.0° of zoom (Fine, set while the game is in a cutscene). The research
// chat's replay of this detector over the 564 clips of Nov 7-9 (docs\focus-clips-2026-11-10.md; analysis\focus-clips-1110): the
// floors above missed 24 of 1,843 camera jumps, all one-frame snaps of a still camera (a 5-7° turn in one frame, 0.32 m and 7° in
// one, a 1.3° zoom), and Lightwarden Motion Blur smeared the whole picture on each. With the finer floors and "Fast swings and zooms
// aren't cuts" on, all 1,843 are caught with 21 false cuts (788 with the old floors and that rule off, as the clips were recorded).
// Outside cutscenes the old floors stay: there a mouse turn of 5° a frame from still would count once, at its start.
internal sealed class CutDetector
{
    public const float MoveDistance = 0.5f;   // game units in one frame
    public const float TurnDegrees = 12f;     // view direction change in one frame
    public const float FoVDegrees = 1.5f;     // FoV change in one frame
    public const float FineMoveDistance = 0.25f, FineTurnDegrees = 5f, FineFoVDegrees = 1.0f;   // (1.27.2) in cutscenes

    public bool SwingsNotCuts = true;
    /// <summary>(1.27.2) The finer floors (FineMoveDistance, ...), for cutscenes.</summary>
    public bool Fine;

    /// <summary>Cuts counted (the camera-cut counter the add-on and the effects see).</summary>
    public uint Count { get; private set; }
    /// <summary>Frames that jumped as much as a cut but carried on the camera's own motion (not counted).</summary>
    public uint Swings { get; private set; }
    /// <summary>This frame was one of those (the autofocus takes the face a swing lands on at once).</summary>
    public bool LastWasSwing { get; private set; }

    private bool have;
    private int steps;                                   // steps known (0-2)
    private Vector3 lastPos, lastDir;
    private float lastFov;
    private Vector3 move1, move2, axis1;                 // the last two moves; the last turn's axis
    private float turn1, turn2, zoom1, zoom2;            // the last two turns (radians, about axis1) and zooms

    /// <summary>No camera this frame (no snapshot or lens): the next one starts fresh.</summary>
    public void Reset() { have = false; steps = 0; LastWasSwing = false; }

    /// <summary>One frame of the camera; true when it cut this frame.</summary>
    public bool Update(Vector3 origin, Vector3 lookAt, float fov)
    {
        // (review) a camera that isn't finite (a bad read) starts the next frame fresh, rather than carrying NaN in its steps
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z) || !float.IsFinite(lookAt.X)
            || !float.IsFinite(lookAt.Y) || !float.IsFinite(lookAt.Z) || !float.IsFinite(fov)) { Reset(); return false; }
        var toTarget = lookAt - origin;
        var direction = toTarget.LengthSquared() > 1e-8f ? Vector3.Normalize(toTarget) : lastDir;
        var cut = false;
        LastWasSwing = false;
        if (have)
        {
            // (1.27.2) the floors: the finer ones in cutscenes
            var moveFloor = Fine ? FineMoveDistance : MoveDistance;
            var turnFloor = Fine ? FineTurnDegrees : TurnDegrees;
            var fovFloor = Fine ? FineFoVDegrees : FoVDegrees;
            // the rule as before (the same arithmetic, so with swings counted it gives the same counter)
            var move = origin - lastPos;
            var moved = Vector3.Distance(origin, lastPos) > moveFloor;
            var turnCos = Math.Clamp(Vector3.Dot(direction, lastDir), -1f, 1f);
            var turn = MathF.Acos(turnCos);
            var turned = turn * 180f / MathF.PI > turnFloor;
            var zoom = fov - lastFov;
            var zoomed = MathF.Abs(fov - lastFov) * 180f / MathF.PI > fovFloor;
            var big = moved || turned || zoomed;
            if (big && SwingsNotCuts && steps > 0)
            {
                // how far this frame lands from the camera's own motion carried on (the nearer of the two predictions)
                var offMove = Vector3.Distance(move, move1);
                var offTurn = Off(direction, turn1);
                var offZoom = MathF.Abs(zoom - zoom1);
                if (steps > 1)
                {
                    offMove = MathF.Min(offMove, Vector3.Distance(move, 2f * move1 - move2));
                    offTurn = MathF.Min(offTurn, Off(direction, MathF.Max(2f * turn1 - turn2, 0f)));
                    offZoom = MathF.Min(offZoom, MathF.Abs(zoom - (2f * zoom1 - zoom2)));
                }
                var jump = (offMove > moveFloor && offMove > 0.5f * move.Length())
                        || (offTurn * 180f / MathF.PI > turnFloor && offTurn > 0.5f * turn)
                        || (offZoom * 180f / MathF.PI > fovFloor && offZoom > 0.5f * MathF.Abs(zoom));
                if (!jump) { big = false; LastWasSwing = true; unchecked { Swings++; } }
            }
            if (big)
            {
                unchecked { Count++; }
                cut = true;
            }
            // this frame's step, for the next (a cut's own jump too: see above)
            var axis = Vector3.Cross(lastDir, direction);
            var len = axis.Length();
            move2 = move1; turn2 = turn1; zoom2 = zoom1;
            move1 = move; zoom1 = zoom;
            if (len > 1e-7f && turn > 1e-6f) { axis1 = axis / len; turn1 = turn; }
            else turn1 = 0f;
            steps = Math.Min(steps + 1, 2);
        }
        lastPos = origin;
        lastDir = direction;
        lastFov = fov;
        have = true;
        return cut;
    }

    // the angle between this frame's direction and the last one turned once more by `angle` about the last turn's axis
    private float Off(Vector3 direction, float angle)
    {
        var pred = angle > 0f ? Vector3.Normalize(Vector3.Transform(lastDir, Quaternion.CreateFromAxisAngle(axis1, angle))) : lastDir;
        return MathF.Acos(Math.Clamp(Vector3.Dot(direction, pred), -1f, 1f));
    }
}
