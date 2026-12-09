using System.IO.MemoryMappedFiles;
using System.Numerics;
namespace MugishadeBridge;
// Mugi-owned section names. Payload offsets share the reviewed LW decoder; no peer feedback bytes.
internal sealed unsafe class Section : IDisposable
{
    readonly MemoryMappedFile file; readonly MemoryMappedViewAccessor view; byte* data;
    public Section(string suffix, int bytes, uint magic, uint version) { file = MemoryMappedFile.CreateOrOpen(@"Local\MugiXIV." + suffix + ".v1", bytes); view = file.CreateViewAccessor(); byte* p = null; view.SafeMemoryMappedViewHandle.AcquirePointer(ref p); data = p; new Span<byte>(p, bytes).Clear(); U(0, magic); U(4, version); }
    public void U(int i, uint n) => *(uint*)(data + i) = n;
    public void F(int i, float n) => *(float*)(data + i) = n;
    public void V(int i, Vector3 v) => *(Vector3*)(data + i) = v;
    public bool HasRoom(int n) => view.Capacity>=n;
    public void Roof(byte[] a) { fixed(byte* p=a) Buffer.MemoryCopy(p,data+524352,a.Length,a.Length); }
    public void Grid(float[] a) { fixed (float* p = a) Buffer.MemoryCopy(p, data + 64, a.Length * 4, a.Length * 4); }
    public void Invalidate(int seq, int tick) { Begin(seq); Volatile.Write(ref *(long*)(data + tick), 0); End(seq); }
    public void Tick(int i) => Volatile.Write(ref *(long*)(data + i), Environment.TickCount64);
    public void Begin(int i) { Interlocked.Increment(ref *(int*)(data + i)); }
    public void End(int i) { Interlocked.Increment(ref *(int*)(data + i)); }
    public void Dispose() { U(0, 0); Thread.MemoryBarrier(); view.SafeMemoryMappedViewHandle.ReleasePointer(); view.Dispose(); file.Dispose(); }
}
