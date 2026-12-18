using Client.Wgsl;
using WebGpuSharp;

namespace Client.Renderer.Resources;

/// <summary>
/// The buffers every opaque mesh draw reads, so a pass binds them once: a draw is only a range of indices and a range
/// of instances, and each instance names its material.
/// </summary>
public sealed class SceneBuffers(ResourceManager loader) : IDisposable
{
    public GpuArena<PbrGBufferShader.Attributes> Vertices { get; } =
        new(loader, "Scene Vertices", BufferUsage.Vertex | BufferUsage.Storage, 1 << 16);

    /// <summary>32-bit, relative to the mesh's first vertex.</summary>
    public GpuArena<u32> Indices { get; } =
        new(loader, "Scene Indices", BufferUsage.Index | BufferUsage.Storage, 1 << 18);

    public GpuArena<PbrGBufferShader.Instance> Instances { get; } =
        new(loader, "Scene Instances", BufferUsage.Storage, 1 << 12);

    public GpuArena<PbrGBufferShader.PbrMaterial> Materials { get; } =
        new(loader, "Scene Materials", BufferUsage.Storage, 1 << 10);

    public void Dispose()
    {
        Vertices.Dispose();
        Indices.Dispose();
        Instances.Dispose();
        Materials.Dispose();
    }
}
