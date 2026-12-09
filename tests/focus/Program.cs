using System.Numerics;
using Lightwarden;
using MugishadeBridge;

static void Check(bool ok, string label) { if (!ok) throw new Exception(label); }
for (int mask = 0; mask < 16; mask++) {
    uint expected = mask >= 8 ? 2u : mask != 0 ? 1u : 0u;
    Check(SpeakerFocus.Mode((mask&8)!=0,(mask&4)!=0,(mask&2)!=0,(mask&1)!=0) == expected, "cutscene gate");
}
Check(SpeakerFocus.Valid(new(.75f,.4f),4) && !SpeakerFocus.Valid(new(float.NaN,0),1) &&
      !SpeakerFocus.Valid(new(1.1f,0),1) && !SpeakerFocus.Valid(Vector2.Zero,-1), "invalid target");

var director = new FocusDirector(); // upstream settings, no game or depth-map reader
var frame = new FocusDirector.Input { CamLook = Vector3.UnitZ, FoV = MathF.PI / 2, Aspect = 1, Speaker = 7, Text = 0 };
var face = new FocusChar { Name = 7, Id = 1, Source = 2, EyeL = new(0,.2f,3), Fwd = -Vector3.UnitZ };
face.EyeR = face.EyeL; // head-point fallback
var page = new Section();
void CheckRaw(bool found, Vector2 uv, float depth) => Check(page.Word(76) == (found ? 1u : 0u) &&
    page.Get(80) == uv.X && page.Get(84) == uv.Y && page.Get(92) == depth, "raw speaker record");
void CheckAF(uint flags, Vector2 uv, float depth, float aperture, uint shot) => Check(page.Word(3948) == flags &&
    page.Get(3952) == depth && page.Get(3956) == aperture && page.Get(3960) == uv.X && page.Get(3964) == uv.Y &&
    page.Word(3968) == shot, "AF record (flags/depth/f-number/UV/shot)");

Vector2 uv = default;
// Replay a settled Talk line, then pan right while the speaker walks away. Track the
// same world point, not the last frame's UV, distance, or the game's raw focus value.
for (int n = 0; n <= 30; n++) {
    frame.T = n / 60d;
    float move = Math.Max(0, n - 15) / 15f;
    frame.CamLook = new(.15f * move, 0, 1);
    face.EyeL.Z = face.EyeR.Z = 3 + move;
    director.Update(frame, [face]);
    var forward = Vector3.Normalize(frame.CamLook);
    float z = Vector3.Dot(face.EyeL, forward);
    Check(director.Valid && director.CutNow == (n == 0) && director.SubjectName == 7 && director.Point == face.EyeL,
          $"speaker point/cut at frame {n}");
    Check(MathF.Abs(director.Focus - (z - FocusDirector.EyeFront)) < .0001f, $"view depth at frame {n}");
    if (n >= 15) Check(director.Why == FocusDirector.Reason.Speaker, "settled speaker not selected");
    // Square viewport, 90-degree vertical FOV. A rightward pan shifts the point left.
    var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, forward));
    uv = new Vector2(.5f + .5f * Vector3.Dot(director.Point, right) / z, .5f - .5f * director.Point.Y / z);
    if (n == 30) Check(MathF.Abs(uv.X - .425f) < .0001f, "panned UV");
    SpeakerFocus.WriteSpeaker(page, true, uv, z);
    SpeakerFocus.WriteAF(page, director.Valid, director.CutNow, uv, director.Focus, director.FNumber, (uint)director.Shot);
    CheckRaw(true, uv, z);
    CheckAF(n == 0 ? 3u : 1u, uv, director.Focus, director.FNumber, (uint)director.Shot);
    Check(director.FNumber == 4 && director.Shot == 3, "default full-shot aperture/classification");
}

// Removing a Talk line must not clear a separately selected AF subject on the wire.
frame.Speaker = frame.Text = -1;
frame.T += 1 / 60d;
director.Update(frame, [face]);
Check(director.Valid && director.Why == FocusDirector.Reason.Face, "face without a raw speaker");
SpeakerFocus.WriteAF(page, true, false, uv, director.Focus, director.FNumber, (uint)director.Shot);
SpeakerFocus.WriteSpeaker(page, false, default, 0);
CheckRaw(false, default, 0);
CheckAF(1, uv, director.Focus, director.FNumber, (uint)director.Shot);

// Empty shot: the upstream director holds mid-shot, but does not carry the
// last shot's subject over a cut when there are no faces or authored focus.
frame.Cut = true;
frame.T += 1 / 60d;
director.Update(frame, []);
Check(!director.Valid && director.Shot == 0 && director.Why == FocusDirector.Reason.None, "empty cut");
SpeakerFocus.WriteAF(page, director.Valid, director.CutNow, default, 0, 0, (uint)director.Shot);
CheckAF(0, default, 0, 0, 0);
frame.Cut = false;
frame.T += 1 / 60d;
director.Update(frame, [face]);
Check(director.Valid, "face before camera loss");

// No camera: stale upstream focus/point floats are not valid output. An empty
// frame after reset must not recover the old subject; a later face must reacquire.
director.Reset();
Check(!director.Valid && director.SubjectName == -1 && director.Shot == 0, "no-camera reset");
frame.T += 1 / 60d;
director.Update(frame, []);
Check(!director.Valid && director.Why == FocusDirector.Reason.None && director.CutNow, "empty shot after reset");
SpeakerFocus.WriteAF(page, director.Valid, director.CutNow, default, 0, 0, (uint)director.Shot);
CheckAF(0, default, 0, 0, 0);
frame.T += 1 / 60d;
director.Update(frame, [face]);
Check(director.Valid && director.SubjectName == 7, "reacquire after camera loss");
SpeakerFocus.WriteAF(page, true, false, uv, director.Focus, float.NaN, (uint)director.Shot);
CheckAF(1, uv, director.Focus, 2.8f, (uint)director.Shot); // invalid f-number fallback
Console.WriteLine("PASS: director replay (speaker, pan, silent face, reset/reacquire) and separate raw/AF wire records");

namespace MugishadeBridge {
    internal sealed class Section {
        readonly uint[] words = new uint[1024];
        public void U(int at, uint n) => words[at / 4] = n;
        public void F(int at, float n) => U(at, BitConverter.SingleToUInt32Bits(n));
        public uint Word(int at) => words[at / 4];
        public float Get(int at) => BitConverter.UInt32BitsToSingle(Word(at));
    }
}
