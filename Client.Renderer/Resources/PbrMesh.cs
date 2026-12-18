using System.Numerics;

namespace Client.Renderer.Resources;

/// <summary>Where a mesh lies in <see cref="SceneBuffers"/>, and a sphere around it in object space.</summary>
public readonly record struct MeshGeometry(GeometryRange Vertices, GeometryRange MeshletVertices, GeometryRange Triangles,
    GeometryRange Meshlets, Vector3 Center, f32 Radius);

/// <summary>A run of elements in one of the <see cref="SceneBuffers"/>.</summary>
public readonly record struct GeometryRange(u32 First, u32 Count);

/// <summary>A mesh's ranges in <see cref="SceneBuffers"/>, freed with its last handle.</summary>
public sealed class PbrMeshData(ResourceManager loader, string label, MeshGeometry geometry)
    : GpuResource<PbrMeshData>(loader, label)
{
    public MeshGeometry Geometry { get; } = geometry;

    protected override void Destroy() => Loader.SceneBuffers.Free(Geometry);

    /// <summary>Another mesh on the same ranges, which doesn't keep them alive.</summary>
    public PbrMeshData Clone(string? label) =>
        new(Loader, $"CopyOf::{Label}::as::{label}", Geometry) { _clone = true };
}

/// <summary>A handle to an opaque mesh, drawn from <see cref="SceneBuffers"/>.</summary>
public sealed class PbrMesh(PbrMeshData data) : GpuResourceHandle<PbrMeshData>(data)
{
    public bool IsDisposed => Data.IsDisposed;
    public MeshGeometry Geometry => Data.Geometry;

    /// <summary>Another handle to the same mesh; the caller disposes it.</summary>
    public PbrMesh Reference() => new(Data);

    public PbrMesh Clone(string? label = null) => new(Data.Clone(label));
}
