using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using Lumina;
using Lumina.Data.Files;
using Lumina.Data.Parsing;
using Lumina.Data.Structs;
using Lumina.Models.Models;

namespace Lightwarden;

// Additional shelter evidence only. A placement's bounding box is for rejection, never a roof.
internal sealed class PlacedRoofField
{
    // 80 m query radius plus the 16 m drift from the centre of a 32 m worker bucket.
    const int Radius = 24, Width = 2 * Radius + 1, Layers = 12, Columns = 5;
    const int MaxPlacements = 65536, MaxPaths = 2048, MaxFileBytes = 8 << 20;
    readonly int x0, z0;
    readonly byte[] counts = new byte[Width * Width * Columns];
    readonly float[] heights = new float[Width * Width * Columns * Layers];

    PlacedRoofField(int centerX, int centerZ)
    {
        x0 = (int)Math.Floor(centerX / 4.0) - Radius;
        z0 = (int)Math.Floor(centerZ / 4.0) - Radius;
    }

    public int Votes(int cellX, int cellZ, float floor)
    {
        int x = cellX - x0, z = cellZ - z0;
        if ((uint)x >= Width || (uint)z >= Width || !float.IsFinite(floor)) return 0;
        int first = (z * Width + x) * Columns, votes = 0;
        for (int c = first; c < first + Columns; c++)
            for (int i = 0; i < counts[c]; i++)
            {
                float dy = heights[c * Layers + i] - floor;
                if (dy >= MistFloorSelection.Gap && dy <= 500f) { votes++; break; }
            }
        return votes;
    }

    readonly record struct Box(Vector3 Min, Vector3 Max);
    // Bounds alone (not Lumina files, decoded meshes, or world placements) can be cheaply reused
    // after moving to another bucket. Key by the archive owner, so other data cannot inherit them.
    static readonly ConditionalWeakTable<GameData, Dictionary<string, Box>> BoundsByArchive = new();

    bool Near(Box box, Matrix4x4 m)
    {
        Vector3 mid = Vector3.Transform((box.Min + box.Max) * .5f, m), half = (box.Max - box.Min) * .5f;
        if (!(half.X >= 0 && half.Y >= 0 && half.Z >= 0)) return false;
        float dx = Math.Abs(m.M11)*half.X + Math.Abs(m.M21)*half.Y + Math.Abs(m.M31)*half.Z;
        float dz = Math.Abs(m.M13)*half.X + Math.Abs(m.M23)*half.Y + Math.Abs(m.M33)*half.Z;
        // Sub-metre props and kilometre-scale backdrop geometry aren't shelter evidence.
        return dx >= .6f && dz >= .6f && dx <= 512 && dz <= 512 && MathF.Abs(mid.Y) < 100000 &&
            mid.X + dx >= x0*4 && mid.X - dx <= (x0+Width)*4 &&
            mid.Z + dz >= z0*4 && mid.Z - dz <= (z0+Width)*4;
    }

    public static PlacedRoofField Build(GameData data, List<(string Path, Matrix4x4 World)> placements,
        int centerX, int centerZ, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var field = new PlacedRoofField(centerX, centerZ);
        if (Math.Abs((long)centerX) > 100000 || Math.Abs((long)centerZ) > 100000) return field;
        var bounds = BoundsByArchive.GetValue(data, _ => new(StringComparer.OrdinalIgnoreCase));
        var groups = new Dictionary<string, List<Matrix4x4>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Math.Min(MaxPlacements, placements.Count); i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            var (path, world) = placements[i];
            if (path is not {Length: > 4 and <= 512} || !path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) ||
                !(path.StartsWith("bg/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("bgcommon/", StringComparison.OrdinalIgnoreCase)) ||
                path.Contains("/bgplate/", StringComparison.OrdinalIgnoreCase) || path.Contains("/vfx/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!groups.TryGetValue(path, out var worlds)) groups[path] = worlds = [];
            worlds.Add(world);
        }

        long bytesLeft = 96 << 20;
        int pathsLeft = MaxPaths, trianglesLeft = 2_000_000, cellsLeft = 4_000_000, verticesLeft = 3_000_000;
        // Prioritise near origins when the archive exceeds a budget; actual culling uses the
        // transformed MDL bounds, since a building can have its pivot nowhere near its roof.
        foreach (var (path, worlds) in groups.OrderBy(g => g.Value.Min(w =>
            MathF.Max(MathF.Abs(w.M41-centerX), MathF.Abs(w.M43-centerZ)))))
        {
            token.ThrowIfCancellationRequested();
            bool known; Box box;
            lock (bounds) known = bounds.TryGetValue(path, out box);
            if (known && !worlds.Exists(w => field.Near(box, w))) continue;
            if (--pathsLeft < 0) break;
            try
            {
                if (data.GetFileMetadata(path) is not { Type: FileType.Model, RawFileSize: > 0 and <= MaxFileBytes } info ||
                    info.RawFileSize > bytesLeft) continue;
                bytesLeft -= info.RawFileSize;
                var mdl = data.GetFile<MdlFile>(path);
                if (mdl == null) continue;
                if (!known)
                {
                    var bb = mdl.ModelBoundingBoxes;
                    if (bb.Min is not {Length: >= 3} || bb.Max is not {Length: >= 3}) continue;
                    box = new(new(bb.Min[0],bb.Min[1],bb.Min[2]), new(bb.Max[0],bb.Max[1],bb.Max[2]));
                    lock (bounds) if (bounds.Count < 16384) bounds[path] = box;
                }
                worlds.RemoveAll(w => !field.Near(box, w));
                if (worlds.Count == 0 || mdl.Lods is not {Length: > 0}) continue;
                var lod = mdl.Lods[0];
                for (int i = lod.MeshIndex; i < lod.MeshIndex + lod.MeshCount; i++)
                {
                    if (!Solid(mdl, lod, i) || !ReadMesh(mdl, i, out var pos, out var idx)) continue;
                    var transformed = new Vector3[pos.Length];
                    foreach (var world in worlds)
                    {
                        token.ThrowIfCancellationRequested();
                        if ((verticesLeft -= pos.Length) < 0) return field;
                        for (int v = 0; v < pos.Length; v++) transformed[v] = Vector3.Transform(pos[v], world);
                        for (int t = 0; t+2 < idx.Length; t += 3)
                        {
                            if ((t & 1023) == 0) token.ThrowIfCancellationRequested();
                            if (--trianglesLeft < 0) return field;
                            int a = idx[t], b = idx[t+1], c = idx[t+2];
                            if (a < pos.Length && b < pos.Length && c < pos.Length)
                                cellsLeft -= field.Raster(transformed[a], transformed[b], transformed[c]);
                            if (cellsLeft <= 0) return field;
                        }
                    }
                }
            }
            // A malformed/unsupported asset is a miss, not an empty result for the entire zone.
            catch (Exception e) when (e is IOException or ArgumentException or IndexOutOfRangeException or OverflowException or InvalidDataException or NotSupportedException) { }
        }
        return field;
    }

    static bool In(int i, int start, int count) => i >= start && i < start + count;
    static bool Solid(MdlFile m, MdlStructs.LodStruct l, int i)
    {
        if (In(i,l.WaterMeshIndex,l.WaterMeshCount) || In(i,l.VerticalFogMeshIndex,l.VerticalFogMeshCount) ||
            In(i,l.ShadowMeshIndex,l.ShadowMeshCount) || In(i,l.TerrainShadowMeshIndex,l.TerrainShadowMeshCount)) return false;
        if (!m.ModelHeader.ExtraLodEnabled) return true;
        var e = m.ExtraLods[0];
        return !In(i,e.LightShaftMeshIndex,e.LightShaftMeshCount) && !In(i,e.GlassMeshIndex,e.GlassMeshCount) &&
            !In(i,e.MaterialChangeMeshIndex,e.MaterialChangeMeshCount) && !In(i,e.CrestChangeMeshIndex,e.CrestChangeMeshCount);
    }

    // Only read positions + indices, not a Lumina Model's full set of materials, UVs, normals,
    // bones and per-vertex attribute arrays. Respect the declared position stream/offset/stride.
    static bool ReadMesh(MdlFile m, int i, out Vector3[] pos, out ushort[] idx)
    {
        pos = []; idx = [];
        if (i >= m.Meshes.Length || i >= m.VertexDeclarations.Length) return false;
        var mesh = m.Meshes[i]; var h = m.FileHeader;
        if (mesh.IndexCount is < 3 or > 750000 || mesh.VertexCount < 3) return false;
        foreach (var p in m.VertexDeclarations[i].VertexElements)
        {
            if (p.Usage != (int)Vertex.VertexUsage.Position || p.UsageIndex != 0 || p.Stream >= mesh.VertexStreamCount) continue;
            bool half = p.Type == (int)Vertex.VertexType.Half4;
            if (!half && p.Type != (int)Vertex.VertexType.Single3 && p.Type != (int)Vertex.VertexType.Single4) return false;
            int stride = mesh.VertexBufferStride[p.Stream], size = half ? 6 : 12;
            long vo = (long)mesh.VertexBufferOffset[p.Stream] + p.Offset, io = 2L * mesh.StartIndex;
            long ve = vo + (mesh.VertexCount-1L)*stride + size, ie = io + mesh.IndexCount*2L;
            if (p.Offset+size > stride || ve > h.VertexBufferSize[0] || ie > h.IndexBufferSize[0] ||
                ve+h.VertexOffset[0] > m.Data.Length || ie+h.IndexOffset[0] > m.Data.Length) return false;
            var data = m.Data.AsSpan();
            pos = new Vector3[mesh.VertexCount]; int at = (int)(h.VertexOffset[0]+vo);
            for (int v = 0; v < pos.Length; v++, at += stride)
                pos[v] = half ? new((float)BinaryPrimitives.ReadHalfLittleEndian(data[at..]), (float)BinaryPrimitives.ReadHalfLittleEndian(data[(at+2)..]), (float)BinaryPrimitives.ReadHalfLittleEndian(data[(at+4)..])) :
                    new(BinaryPrimitives.ReadSingleLittleEndian(data[at..]), BinaryPrimitives.ReadSingleLittleEndian(data[(at+4)..]), BinaryPrimitives.ReadSingleLittleEndian(data[(at+8)..]));
            idx = new ushort[mesh.IndexCount]; at = (int)(h.IndexOffset[0]+io);
            for (int t = 0; t < idx.Length; t++, at += 2) idx[t] = BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
            return true;
        }
        return false;
    }

    int Raster(Vector3 a, Vector3 b, Vector3 c)
    {
        var u = b-a; var v = c-a; var n = Vector3.Cross(u,v);
        float len2 = n.LengthSquared();
        if (!float.IsFinite(len2) || MathF.Abs(n.Y) < .05f || n.Y*n.Y < .25f*len2) return 0;
        var lo = Vector3.Min(a,Vector3.Min(b,c)); var hi = Vector3.Max(a,Vector3.Max(b,c));
        if (lo.Y < -100000 || hi.Y > 100000) return 0;
        // Clip in floating point BEFORE converting to cell indices.
        float left = Math.Max(x0,lo.X*.25f), right = Math.Min(x0+Width,hi.X*.25f);
        float top = Math.Max(z0,lo.Z*.25f), bottom = Math.Min(z0+Width,hi.Z*.25f);
        if (!(left <= right && top <= bottom)) return 0;
        int xMin = (int)MathF.Floor(left), xMax = Math.Min(x0+Width-1,(int)MathF.Floor(right));
        int zMin = (int)MathF.Floor(top), zMax = Math.Min(z0+Width-1,(int)MathF.Floor(bottom));
        float inv = -1f/n.Y;
        for (int z = zMin; z <= zMax; z++) for (int x = xMin; x <= xMax; x++)
        {
            int first = ((z-z0)*Width + x-x0)*Columns;
            for (int k = 0; k < Columns; k++)
            {
                float dx = (x+.5f)*4 + (k==0 ? 0 : (k&1)!=0 ? 1.2f : -1.2f) - a.X;
                float dz = (z+.5f)*4 + (k==0 ? 0 : k>2 ? 1.2f : -1.2f) - a.Z;
                float ub = (dx*v.Z - dz*v.X)*inv, vc = (u.X*dz - u.Z*dx)*inv;
                if (ub < -1e-6f || vc < -1e-6f || ub+vc > 1.000001f) continue;
                float y = a.Y + ub*u.Y + vc*v.Y;
                int col = first+k, slot = col*Layers, count = counts[col];
                if (count == Layers || !float.IsFinite(y)) continue;
                int j = 0; while (j < count && MathF.Abs(heights[slot+j]-y) > .025f) j++;
                if (j == count) { heights[slot+count] = y; counts[col]++; }
            }
        }
        return (xMax-xMin+1)*(zMax-zMin+1);
    }
}
