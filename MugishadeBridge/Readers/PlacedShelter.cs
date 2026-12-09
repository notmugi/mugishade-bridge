using Lumina;
using System.Numerics;
namespace Lightwarden;

// Only immutable managed results cross back to the framework thread. File reads and triangle
// processing must not stall login, and a result for a previous territory must never leak across.
internal sealed class PlacedShelter : IDisposable
{
    readonly record struct Key(uint Zone,string Bg,int X,int Z);
    readonly record struct Result(Key Key, PlacedRoofField? Field, int Count, string? Failure);
    CancellationTokenSource stop=new();
    public void Pause(){ready=null;stop.Cancel();}
    Task<Result>? job;
    Result? ready;
    // Accessed on the single worker only, never from the game thread.
    string? archiveBg;
    List<(string Path, Matrix4x4 World)>? archive;
    public void Reset()=>ready=null;
    public bool Update(GameData data,uint zone,string bg,int cx,int cz,Action<string> report) {
        var key=new Key(zone,bg,cx>>3,cz>>3); bool changed=false;
        if(ready is {} old && (old.Key.Zone!=zone||old.Key.Bg!=bg)){ready=null;changed=true;}
        if(stop.IsCancellationRequested){
            // A quick off/on must not start a second worker or accept the cancelled result.
            if(job is {IsCompleted:false})return false;
            job=null;stop.Dispose();stop=new();
        }
        if(job is {IsCompleted:true}) {
            var r=job.GetAwaiter().GetResult();job=null;
            if(r.Key==key){ready=r;changed=true;if(r.Failure!=null)report(r.Failure);}
        }
        if(job==null && ready?.Key!=key) { var token=stop.Token;
            job=Task.Run(()=>{
                try {
                    if(archiveBg!=bg||archive==null){archive=RoofPlacements.Read(data,bg,token);archiveBg=bg;}
                    var field=archive.Count==0?null:PlacedRoofField.Build(data,archive,key.X*32+16,key.Z*32+16,token);
                    return new Result(key,field,archive.Count,null);
                } catch(OperationCanceledException) when(token.IsCancellationRequested){return new Result(key,null,0,null);}
                catch(Exception e){return new Result(key,null,0,"Placed roof read: "+e.Message);}
            });
        }
        return changed;
    }
    public void Apply(int cx,int cz,float[] floors,byte[] votes) {
        if(ready?.Field is not {} field)return;
        // Ground shader's measured window is 32x32. Leave a guard band to avoid
        // popping at the camera cell boundary; never scan the entire 256x256 wire grid.
        for(int z=cz-20;z<=cz+20;z++)for(int x=cx-20;x<=cx+20;x++) {
            int s=((z&255)*256+(x&255));float lo=floors[2*s],hi=floors[2*s+1];
            if(!(MathF.Abs(lo)<1e6f && MathF.Abs(hi)<1e6f && hi>=lo))continue;
            int bits=votes[s],l=Math.Max(bits&15,field.Votes(x,z,lo));
            int h=Math.Max(bits>>4,hi==lo?l:field.Votes(x,z,hi));votes[s]=(byte)(l|(h<<4));
        }
    }
    public void Dispose(){stop.Cancel();try{job?.GetAwaiter().GetResult();}finally{stop.Dispose();}}
}
