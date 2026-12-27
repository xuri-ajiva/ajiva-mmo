using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Resources;

/// <summary>
/// A typed GPU buffer that grows on demand. Owns its <see cref="Buffer"/> when <c>cleanUp</c> is set; replaced and
/// disposed buffers are retired to the end of the frame, because commands being recorded may still reference them.
/// </summary>
public class AjivaBuffer<T>(
    ResourceManager loader,
    string? label,
    Buffer? buffer,
    BufferUsage usage,
    u64 count,
    bool cleanUp)
    : IAjivaVersionedObject where T : unmanaged
{
    private i32 _disposed;

    public BufferUsage Usage { get; } = usage;
    public static readonly u32 SizeOfT = (u32)Unsafe.SizeOf<T>();

    // Null only until the first ResizeWithoutDataPreserve, which ResourceManager.CreateBuffer always calls.
    public Buffer Buffer { get; private set; } = buffer!;
    public u64 OffsetBytes { get; private set; } = 0;
    public u64 Count { get; private set; } = count;
    public u64 Size => Count * SizeOfT;
    private static u64 NextValidBufferSize(u64 size) => (size + 15) / 16 * 16;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        GC.SuppressFinalize(this);
        RetireBuffer(Buffer);
    }

    ~AjivaBuffer()
    {
        if (Volatile.Read(ref _disposed) != 0 || !cleanUp || Buffer is null) return;
        loader.Logger.LogWarning("AjivaBuffer {Label} was not disposed; retiring its buffer", label);
        loader.Retire(Buffer);
    }

    public u64 Version { get; private set; } = IAjivaVersionedObject.Sentinel;

    public void QueuedWrite(ReadOnlySpan<T> data, Queue queue)
        => QueuedWrite(data, 0, queue);

    /// <summary>
    /// Writes <paramref name="data"/> at element <paramref name="startElement"/>. WebGPU needs write sizes in multiples
    /// of 4 bytes, so a trailing partial word (an odd number of u16 indices) is written zero-padded; the buffer's
    /// 16-byte size rounding leaves room for it.
    /// </summary>
    public void QueuedWrite(ReadOnlySpan<T> data, u32 startElement, Queue queue)
    {
        if (loader.Logger.IsEnabled(LogLevel.Trace))
            loader.Logger.LogTrace("Queued Writing Buffer {Label} with {Size} new values", label, data.Length);

        var bytes = MemoryMarshal.AsBytes(data);
        var offset = OffsetBytes + startElement * SizeOfT;
        var alignedLength = bytes.Length & ~3;
        if (alignedLength > 0)
            queue.WriteBuffer(Buffer, offset, bytes[..alignedLength]);
        if (alignedLength == bytes.Length) return;

        Span<byte> tail = stackalloc byte[4];
        tail.Clear();
        bytes[alignedLength..].CopyTo(tail);
        queue.WriteBuffer(Buffer, offset + (u64)alignedLength, (ReadOnlySpan<byte>)tail);
    }

    public void ResizeWithoutDataPreserve(u64 newCount, bool forceNewBuffer = false)
    {
        if (!forceNewBuffer && newCount <= Count)
        {
            return;
        }

        var previous = Buffer;
        var range = loader.CreateBufferRaw(Usage, NextValidBufferSize(newCount * SizeOfT), label);
        Debug.Assert(range.Size >= newCount * SizeOfT);
        Buffer = range.Buffer;
        OffsetBytes = range.Offset;
        Count = newCount;
        RetireBuffer(previous);
    }

    private void RetireBuffer(Buffer? retired)
    {
        if (!cleanUp || retired is null) return;
        loader.Retire(retired);
    }
}
