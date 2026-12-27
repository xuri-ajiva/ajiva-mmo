using Engine.Client.Renderer.Pipelines;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Interception;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Culling;

/// <summary>What a view drew, out of what its draw list held.</summary>
public readonly record struct MeshletCounts(u32 Meshlets, u64 AllMeshlets, u32 Triangles, u64 AllTriangles);

/// <summary>Copies to the CPU how much a view drew, a few frames late and without waiting.</summary>
[ExcludeFromInterception]
internal sealed class MeshletCounter : IDisposable
{
    private const u32 Elements = 6;

    private readonly ResourceManager _loader;
    private readonly Buffer _readback;
    private (Task<MapAsyncStatus> Map, u64 AllMeshlets, u64 AllTriangles)? _pending;

    public MeshletCounter(ResourceManager loader)
    {
        _loader = loader;
        _readback = loader.Gpu.Device.CreateBuffer(new BufferDescriptor
            { Label = "Meshlet Counts", Usage = BufferUsage.MapRead | BufferUsage.CopyDst, Size = Elements * sizeof(u32) });
    }

    /// <summary>The last counts that arrived.</summary>
    public MeshletCounts? Latest { get; private set; }

    /// <summary>
    /// Takes counts that arrived and asks for those of <paramref name="view"/>, unless some are still on their way.
    /// Call after the view's culling was submitted.
    /// </summary>
    public void Update(Queue queue, MeshletView view)
    {
        if (_pending is { } pending)
        {
            if (!pending.Map.IsCompleted) return;
            _pending = null;
            if (pending.Map.Result != MapAsyncStatus.Success)
                throw new InvalidOperationException($"Mapping the meshlet counts failed with {pending.Map.Result}.");
            _readback.GetConstMappedRange<u32>(0, Elements, arguments =>
                Latest = new MeshletCounts(arguments[4], pending.AllMeshlets, arguments[5], pending.AllTriangles));
            _readback.Unmap();
        }

        if (!view.Drawable)
        {
            Latest = default(MeshletCounts);
            return;
        }

        // The header of DrawArgumentsShader.Arguments; the late one goes on counting from the early one.
        using (var commands = _loader.Gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor { Label = "Meshlet Counts" }))
        {
            commands.CopyBufferToBuffer(view.LateDrawable ? view.LateArguments : view.Arguments, 0, _readback, 0,
                Elements * sizeof(u32));
            commands.FinishAndSubmit(queue);
        }

        var most = view.Draws.Most;
        _pending = (_readback.MapAsync(MapMode.Read), most.Meshlets, most.Triangles);
    }

    public void Dispose() => _loader.Retire(_readback);
}
