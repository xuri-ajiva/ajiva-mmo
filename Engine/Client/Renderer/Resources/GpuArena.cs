using System.Runtime.CompilerServices;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Resources;

/// <summary>
/// One GPU buffer shared by many users, each holding a range of elements. When it is full it is replaced by a larger
/// one holding the same data at the same offsets, so ranges stay valid but <see cref="Buffer"/> changes: bind it anew
/// every frame, and make bind groups on it again when it is another object.
/// </summary>
/// <remarks>
/// Any thread, because meshes may upload off the render thread. The lock keeps a write from landing in the old buffer
/// after its contents were copied. The old buffer is retired, so commands being recorded may still use it.
/// </remarks>
public sealed class GpuArena<T> : IDisposable where T : unmanaged
{
    private static readonly u32 Stride = (u32)Unsafe.SizeOf<T>();

    private readonly ResourceManager _loader;
    private readonly string _label;
    private readonly BufferUsage _usage;
    private readonly RangeAllocator _ranges;
    private readonly Lock _lock = new();
    private Buffer _buffer;

    public GpuArena(ResourceManager loader, string label, BufferUsage usage, u32 initialCapacity)
    {
        _loader = loader;
        _label = label;
        _usage = usage | BufferUsage.CopyDst | BufferUsage.CopySrc;
        _ranges = new RangeAllocator(initialCapacity);
        _buffer = CreateBuffer(initialCapacity);
    }

    public Buffer Buffer
    {
        get
        {
            lock (_lock) return _buffer;
        }
    }

    /// <summary>Bytes in use and bytes the buffer holds, for tools.</summary>
    public (u64 Used, u64 Capacity) Bytes
    {
        get
        {
            lock (_lock) return ((u64)_ranges.Used * Stride, (u64)_ranges.Capacity * Stride);
        }
    }

    /// <summary>Takes <paramref name="count"/> (at least 1) elements; their contents are undefined until written.</summary>
    /// <returns>The first element's index.</returns>
    public u32 Allocate(u32 count)
    {
        lock (_lock)
        {
            if (_ranges.TryAllocate(count, out var offset)) return offset;
            Grow(count);
            return _ranges.TryAllocate(count, out offset)
                ? offset
                : throw new InvalidOperationException($"{_label} has no room for {count} elements after growing.");
        }
    }

    /// <summary>Allocates a range and writes it.</summary>
    public u32 Allocate(ReadOnlySpan<T> data)
    {
        var offset = Allocate((u32)data.Length);
        Write(offset, data);
        return offset;
    }

    public void Write(u32 offset, ReadOnlySpan<T> data)
    {
        lock (_lock) _loader.Gpu.Queue.WriteBuffer(_buffer, (u64)offset * Stride, data);
    }

    /// <summary>
    /// Returns a range. Commands not submitted yet must not read it any more, so free it in the Retire stage.
    /// </summary>
    public void Free(u32 offset, u32 count)
    {
        lock (_lock) _ranges.Free(offset, count);
    }

    private void Grow(u32 count)
    {
        var limit = _loader.Gpu.Device.GetLimits();
        var most = Math.Min(Math.Min(limit.MaxBufferSize, limit.MaxStorageBufferBindingSize) / Stride, u32.MaxValue);
        var needed = (u64)_ranges.Capacity + count;
        if (needed > most)
            throw new InvalidOperationException(
                $"{_label} needs {needed} elements of {Stride} bytes; the device allows {most}.");

        var previous = _buffer;
        var previousBytes = (u64)_ranges.Capacity * Stride;
        var capacity = (u32)Math.Min(Math.Max(needed, _ranges.Capacity * 3ul / 2), most);
        _buffer = CreateBuffer(capacity);
        _ranges.Grow(capacity);
        using (var commands = _loader.Gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor { Label = $"Grow {_label}" }))
        {
            commands.CopyBufferToBuffer(previous, 0, _buffer, 0, previousBytes);
            _loader.Gpu.Queue.Submit([commands.Finish()]);
        }

        _loader.Retire(previous);
    }

    private Buffer CreateBuffer(u32 capacity) => _loader.Gpu.Device.CreateBuffer(new BufferDescriptor
        { Label = _label, Usage = _usage, Size = (u64)capacity * Stride });

    public void Dispose() => _loader.Retire(_buffer);
}
