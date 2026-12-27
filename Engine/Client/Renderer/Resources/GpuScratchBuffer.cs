using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Resources;

/// <summary>
/// A buffer written anew for every use, which only grows. Growing replaces it and drops its contents; the old one is
/// retired, so commands recorded before still use it.
/// </summary>
internal sealed class GpuScratchBuffer(ResourceManager loader, string label, BufferUsage usage) : IDisposable
{
    private Buffer? _buffer;

    /// <summary>The buffer, at least <paramref name="bytes"/> large unless that exceeds what the device allows.</summary>
    public Buffer Ensure(u64 bytes)
    {
        var size = _buffer?.GetSize() ?? 0;
        if (_buffer is not null && size >= bytes) return _buffer;

        var limits = loader.Gpu.Device.GetLimits();
        // Whole 16-byte steps: a binding's size is a multiple of 4 and covers at least one element.
        var most = Math.Min(limits.MaxBufferSize, limits.MaxStorageBufferBindingSize) / 16 * 16;
        var wanted = Math.Min((Math.Max(bytes, size * 3 / 2) + 15) / 16 * 16, most);
        if (_buffer is not null)
        {
            if (wanted <= size) return _buffer;
            loader.Retire(_buffer);
        }

        return _buffer = loader.Gpu.Device.CreateBuffer(new BufferDescriptor { Label = label, Usage = usage, Size = wanted });
    }

    public void Dispose()
    {
        if (_buffer is not null) loader.Retire(_buffer);
        _buffer = null;
    }
}
