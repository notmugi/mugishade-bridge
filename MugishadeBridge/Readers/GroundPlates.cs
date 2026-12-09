// Plate selection/rasterization adapted from Lightwarden MistTerrain (AGPL; see README).
using System.Numerics;
using Lumina;
using Lumina.Data.Files;
using Lumina.Models.Models;
namespace Lightwarden;

internal sealed class GroundPlates : IDisposable
{
    readonly CancellationTokenSource stop = new();
    Task<MistTerrainMath.Grid?[]>? job;
    (uint Zone,int X,int Z) requested, loaded;
    bool usable;
    MistTerrainMath.Grid?[] grids = [];
    public void Reset() { usable=false; requested=loaded=default; grids=[]; }
    // One bounded worker; never publish a finished job into a different zone/window.
    public bool Update(GameData data,uint zone,string bg,int cx,int cz,Action<string> warn)
    {
        var key=(zone,cx>>3,cz>>3); bool changed=false;
        if(job is {IsCompleted:true}) {
            try { var result=job.GetAwaiter().GetResult(); if(requested==key){grids=result;loaded=key;usable=true;changed=true;} }
            catch(Exception e){if(requested==key){warn("Ground plate read: "+e.Message);loaded=key;usable=true;grids=[];changed=true;}}
            job=null;
        }
        if(job==null && (!usable||loaded!=key)) { requested=key; var token=stop.Token;
            job=Task.Run(()=>Read(data,bg,key.Item2*32+16,key.Item3*32+16,token),token); }
        return changed;
    }
    public int Assemble(int cx,int cz,float[] window,bool plateOnlyFloor=false)=>MistTerrainMath.Assemble(grids,cx,cz,window,plateOnlyFloor);
    public static MistTerrainMath.Grid?[] Read(GameData data,string bg,int x,int z,CancellationToken stop)
    {
        if(bg.StartsWith("bg/",StringComparison.OrdinalIgnoreCase))bg=bg[3..];
        int k=bg.IndexOf("/level/",StringComparison.OrdinalIgnoreCase);if(k<=0)return [];
        var folder="bg/"+bg[..k]+"/bgplate";var tera=data.GetFile<TeraFile>(folder+"/terrain.tera");
        if(tera==null||tera.PlateCount>4096||tera.PlateSize==0)return [];
        var selected=new List<MistTerrainMath.Grid?>();float reach=80+tera.PlateSize*.5f;
        for(int i=0;i<tera.PlateCount;i++){stop.ThrowIfCancellationRequested();var c=tera.GetPlatePosition(i);
            if(MathF.Abs(c.X-x)<=reach&&MathF.Abs(c.Y-z)<=reach)selected.Add(ReadPlate(data,$"{folder}/{i:D4}.mdl",c.X,c.Y,out _));}
        return selected.ToArray();
    }
    public void Dispose(){stop.Cancel();try{job?.GetAwaiter().GetResult();}catch(Exception){}stop.Dispose();}
    private static MistTerrainMath.Grid? ReadPlate(GameData data, string path, float x, float z, out int rule)
    {
        rule = 0;
        var mdl = data.GetFile<MdlFile>(path);
        if (mdl == null) return null;
        var model = new Model(mdl, Model.ModelLod.High, 1);
        var hasGround = false;
        foreach (var mesh in model.Meshes)
            if (mesh?.Types != null && mesh.Vertices != null && mesh.Indices != null && mesh.Indices.Length >= 3)
                foreach (var t in mesh.Types) if (t is Mesh.MeshType.Main) hasGround = true;
        var meshes = new List<(float[] Pos, uint[] Idx)>();
        foreach (var mesh in model.Meshes)
        {
            if (mesh == null || mesh.Vertices == null || mesh.Indices == null || mesh.Indices.Length < 3) continue;
            bool ground = false, standIn = false, skip = false;
            if (mesh.Types != null)
                foreach (var t in mesh.Types)
                {
                    if (t is Mesh.MeshType.Main) ground = true;
                    if (t is Mesh.MeshType.Shadow or Mesh.MeshType.TerrainShadow) standIn = true;
                    if (t is Mesh.MeshType.Water or Mesh.MeshType.VerticalFog or Mesh.MeshType.LightShaft or Mesh.MeshType.Glass) skip = true;
                }
            if (skip || (hasGround && standIn && !ground)) continue;
            var nv = mesh.Vertices.Length;
            var pos = new float[nv * 3];
            for (var v = 0; v < nv; v++)
            {
                var p = mesh.Vertices[v].Position ?? Vector4.Zero;
                pos[v * 3] = p.X; pos[v * 3 + 1] = p.Y; pos[v * 3 + 2] = p.Z;
            }
            var idx = new uint[mesh.Indices.Length - mesh.Indices.Length % 3];
            for (var k = 0; k < idx.Length; k++) idx[k] = mesh.Indices[k];
            meshes.Add((pos, idx));
        }
        if (meshes.Count == 0) return null;
        rule = MistTerrainMath.PlaceRule(meshes, x, z);
        return rule == 2 ? MistTerrainMath.Rasterize(meshes, 0f, 0f) : MistTerrainMath.Rasterize(meshes, x, z);
    }

}
