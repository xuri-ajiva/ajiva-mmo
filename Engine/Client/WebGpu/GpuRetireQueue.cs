using System.Collections.Concurrent;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.WebGpu;

/// <summary>
/// Defers disposal of GPU resources to the end of the frame. A resource retired mid-frame can still be referenced by
/// bind groups or commands being recorded, so owners hand it here instead of disposing it in place. Any thread may
/// retire; the render loop calls <see cref="Flush"/> in its Retire stage, after the frame was submitted. Dawn keeps
/// memory alive for work already on the GPU, so no further delay is needed. Transient objects (encoders, passes, the
/// swapchain frame) live in <c>using</c> scopes and never come here.
/// </summary>
public sealed class GpuRetireQueue(ILogger<GpuRetireQueue> logger) : IDisposable
{
    private const int MaxShutdownPasses = 16;
    private readonly ConcurrentQueue<IDisposable> _pending = new();

    public int PendingCount => _pending.Count;

    public void Retire(IDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        _pending.Enqueue(resource);
    }

    /// <summary>Destroys the buffer's memory, then releases it, in the next flush.</summary>
    public void Retire(Buffer buffer) => Retire(new Destruction(buffer, buffer.Destroy));

    /// <summary>Destroys the texture's memory, then releases it, in the next flush. Its views are retired separately.</summary>
    public void Retire(Texture texture) => Retire(new Destruction(texture, texture.Destroy));

    private sealed class Destruction(IDisposable resource, Action destroy) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                destroy();
            }
            finally
            {
                resource.Dispose();
            }
        }

        public override string ToString() => resource.ToString() ?? nameof(Destruction);
    }

    /// <summary>
    /// Disposes what was retired before this call. Resources retired while flushing (an owner retiring its children)
    /// wait for the next flush. A failing disposal is logged and does not stop the others.
    /// </summary>
    /// <returns>The number of resources disposed.</returns>
    public int Flush()
    {
        var disposed = 0;
        for (var remaining = _pending.Count; remaining > 0 && _pending.TryDequeue(out var resource); remaining--)
        {
            try
            {
                resource.Dispose();
                disposed++;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Disposing retired GPU resource {Resource} failed", resource);
            }
        }

        return disposed;
    }

    /// <summary>Flushes until nothing is left, for shutdown. Call it before the device is destroyed.</summary>
    public void Dispose()
    {
        for (var pass = 0; pass < MaxShutdownPasses; pass++)
        {
            if (_pending.IsEmpty) return;
            Flush();
        }

        logger.LogWarning("{Count} retired GPU resources keep retiring others; left to their finalizers",
            _pending.Count);
    }
}
