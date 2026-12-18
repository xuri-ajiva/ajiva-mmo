using Client.Wgsl;

namespace Client.Renderer.Resources;

/// <summary>Where a mesh lies in <see cref="SceneBuffers"/>.</summary>
public readonly record struct GeometryRange(u32 FirstVertex, u32 VertexCount, u32 FirstIndex, u32 IndexCount);

/// <summary>A mesh's range in <see cref="SceneBuffers"/>, freed with its last handle.</summary>
public sealed class PbrMeshData(ResourceManager loader, string label, GeometryRange range)
    : GpuResource<PbrMeshData>(loader, label)
{
    public GeometryRange Range { get; } = range;

    protected override void Destroy()
    {
        Loader.SceneBuffers.Vertices.Free(Range.FirstVertex, Range.VertexCount);
        Loader.SceneBuffers.Indices.Free(Range.FirstIndex, Range.IndexCount);
    }

    /// <summary>Another mesh on the same range, which doesn't keep it alive.</summary>
    public PbrMeshData Clone(string? label) =>
        new(Loader, $"CopyOf::{Label}::as::{label}", Range) { _clone = true };
}

/// <summary>A handle to an opaque mesh, drawn from <see cref="SceneBuffers"/>.</summary>
public sealed class PbrMesh(PbrMeshData data) : GpuResourceHandle<PbrMeshData>(data)
{
    public bool IsDisposed => Data.IsDisposed;
    public GeometryRange Range => Data.Range;

    /// <summary>Another handle to the same mesh; the caller disposes it.</summary>
    public PbrMesh Reference() => new(Data);

    public PbrMesh Clone(string? label = null) => new(Data.Clone(label));
}
