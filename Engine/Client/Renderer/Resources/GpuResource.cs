namespace Engine.Client.Renderer.Resources;

/// <summary>
/// GPU objects shared by one or more <see cref="GpuResourceHandle{T}"/>s. Each handle holds one reference; the last
/// one released retires the GPU objects to the end of the frame. A clone shares another resource's GPU objects
/// without owning them.
/// </summary>
public abstract class GpuResource<TSelf>(
    ResourceManager loader,
    string label
) : IAjivaVersionedObject where TSelf : GpuResource<TSelf>
{
    protected internal readonly ResourceManager Loader = loader;
    public string Label { get; set; } = label;
    public static readonly string SelfName = typeof(TSelf).Name;

    protected internal i32 RefCount;
    private i32 _retired;
    protected bool _clone;
    public bool IsClone => _clone;
    public u64 Version { get; protected set; } = IAjivaVersionedObject.Sentinel;

    public void AddRef()
    {
        Interlocked.Increment(ref RefCount);
    }

    public bool IsDisposed => Volatile.Read(ref RefCount) <= 0;

    /// <summary>
    /// Releases one reference. Data that no handle ever referenced (a load's temporary texture) is released by its
    /// creator with this too, so reaching zero or below retires the GPU objects, once.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Decrement(ref RefCount) > 0) return;
        if (_clone || Interlocked.Exchange(ref _retired, 1) != 0) return;
        Loader.Logger.LogDebug("Released {SelfName} {Label}", SelfName, Label);
        Loader.Retire(new Retirement(this));
    }

    /// <summary>Disposes the GPU objects. Runs in the render loop's Retire stage, after the frame was submitted.</summary>
    protected abstract void Destroy();

    private sealed class Retirement(GpuResource<TSelf> resource) : IDisposable
    {
        public void Dispose() => resource.Destroy();
        public override string ToString() => $"{SelfName} {resource.Label}";
    }
}

/// <summary>What caches and tools need from a handle, whatever its resource type.</summary>
internal interface IGpuResourceHandle : IDisposable
{
    string Name { get; }

    /// <summary>The handles sharing the resource, this one included.</summary>
    i32 References { get; }
}

public class GpuResourceHandle<T> : IAjivaVersionedObject, IGpuResourceHandle where T : GpuResource<T>
{
    private i32 _disposed;

    protected GpuResourceHandle(T data)
    {
        Interlocked.Increment(ref data.RefCount);
        Data = data;
    }

    protected internal T Data { get; private set; }

    internal ResourceManager Loader => Data.Loader;

    // The finalizer thread must not call into WebGPU, so a forgotten handle releases its reference in the Retire stage.
    ~GpuResourceHandle()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var data = Data;
        data.Loader.Logger.LogWarning("{Handle} for {Label} was not disposed; releasing it in the Retire stage",
            GetType().Name, data.Label);
        data.Loader.Retire(data);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        GC.SuppressFinalize(this);
        Data.Dispose();
    }

    private u64 _version = IAjivaVersionedObject.Sentinel;

    public u64 Version => _version + Data.Version;

    public string Name => Data.Label;

    i32 IGpuResourceHandle.References => Volatile.Read(ref Data.RefCount);

    internal void Assign(GpuResourceHandle<T> other) =>
        Assign(other.Data);

    internal void Assign(T tmp)
    {
        Interlocked.Increment(ref tmp.RefCount);
        _version += 1 + (Data.Version > tmp.Version ? 1ul : 0ul) * (Data.Version - tmp.Version);
        Data.Dispose();
        Data = tmp;
    }
}
