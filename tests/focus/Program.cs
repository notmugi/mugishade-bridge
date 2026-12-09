using System;
using System.Numerics;
using MugishadeBridge;
var page = new Section(); var uv = new Vector2(.75f,.4f);
foreach (var found in new[]{true,false}) {
    var p = found ? uv : default; float z = found ? 4f : 0;
    SpeakerFocus.WriteSpeaker(page, found, p, z); SpeakerFocus.WriteAF(page, found, true, p, z, float.NaN);
    if (page.words[19] != (found?1:0) || page.words[987] != (found?3:0) || page.Get(80)!=p.X || page.Get(84)!=p.Y || page.Get(92)!=z || page.Get(3952)!=z || page.Get(3956)!=(found?2.8f:0) || page.Get(3960)!=p.X || page.Get(3964)!=p.Y) throw new Exception("wire layout");
}
if (!SpeakerFocus.Valid(uv,4) || SpeakerFocus.Valid(new(float.NaN,0),1) || SpeakerFocus.Valid(new(1.1f,0),1) || SpeakerFocus.Valid(uv,-1)) throw new Exception("invalid target");
Console.WriteLine("speaker acquisition, release and AF wire fields passed");
namespace MugishadeBridge { internal class Section { public readonly uint[] words=new uint[1024]; public void U(int at,uint n)=>words[at/4]=n; public void F(int at,float n)=>U(at,BitConverter.SingleToUInt32Bits(n)); public float Get(int at)=>BitConverter.UInt32BitsToSingle(words[at/4]); } }
