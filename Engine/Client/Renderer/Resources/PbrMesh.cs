using System.Numerics;
using Engine.Client.Renderer.Detail;
using Engine.Common.Core.Assets;

namespace Engine.Client.Renderer.Resources;

/// <summary>Where a mesh lies in <see cref="SceneBuffers"/>, and a sphere and a box around it, both with the same centre, in object space.</summary>
/// <param name="MostDrawn">The most triangles that are drawn at once, see <see cref="MeshletMesh"/>.</param>
/// <param name="Deforms">Whether its vertices move, so that only the sphere around all of it can be trusted.</param>
public readonly record struct MeshGeometry(GeometryRange Vertices, GeometryRange MeshletData, GeometryRange Meshlets,
    GeometryRange Runs, u32 MostDrawn, Vector3 Center, f32 Radius, Vector3 HalfExtents, bool Deforms = false);

/// <summary>A run of elements in one of the <see cref="SceneBuffers"/>.</summary>
public readonly record struct GeometryRange(u32 First, u32 Count);

/// <summary>Skeleton, GPU skin-weight range, and unmutated meshlet template for a rigged rest-pose mesh.</summary>
public sealed class SkinnedMeshInfo(
    SkeletonData skeleton,
    GeometryRange skinVertices,
    MeshletMesh meshletTemplate)
{
    public SkeletonData Skeleton { get; } = skeleton;
    public GeometryRange SkinVertices { get; } = skinVertices;
    public MeshletMesh MeshletTemplate { get; } = meshletTemplate;
}

/// <summary>A mesh's ranges in <see cref="SceneBuffers"/>, freed with its last handle.</summary>
public sealed class PbrMeshData(ResourceManager loader, string label, MeshGeometry geometry, SkinnedMeshInfo? skin = null)
    : GpuResource<PbrMeshData>(loader, label)
{
    public MeshGeometry Geometry { get; private set; } = geometry;
    public SkinnedMeshInfo? Skin { get; } = skin;

    /// <summary>See <see cref="MeshBlobHeader.TextureDensity"/>; 0 if unknown.</summary>
    public Vector2 TextureDensity { get; init; }

    /// <summary>What of it is loaded, if it is an asset.</summary>
    public StreamedAsset? Detail { get; internal set; }

    /// <summary>Updates the coarse object-space bounding sphere (used for animated meshes whose pose changes each frame).</summary>
    public void UpdateBounds(Vector3 center, f32 radius) =>
        Geometry = Geometry with { Center = center, Radius = radius };

    /// <summary>Takes over another upload of the same mesh, with more or fewer levels of detail. Only between frames.</summary>
    public void Replace(MeshGeometry geometry)
    {
        Loader.SceneBuffers.Free(Geometry);
        Geometry = geometry;
    }

    protected override void Destroy()
    {
        Loader.SceneBuffers.Free(Geometry);
        if (Skin is { SkinVertices.Count: > 0 } skin)
            Loader.SceneBuffers.FreeSkinVertices(skin.SkinVertices);
    }

    /// <summary>Another mesh on the same ranges, which doesn't keep them alive.</summary>
    public PbrMeshData Clone(string? label) =>
        new(Loader, $"CopyOf::{Label}::as::{label}", Geometry, Skin) { _clone = true, TextureDensity = TextureDensity };
}

/// <summary>A handle to an opaque mesh, drawn from <see cref="SceneBuffers"/>.</summary>
public sealed class PbrMesh(PbrMeshData data) : GpuResourceHandle<PbrMeshData>(data)
{
    public bool IsDisposed => Data.IsDisposed;
    public MeshGeometry Geometry => Data.Geometry;
    public SkinnedMeshInfo? Skin => Data.Skin;

    public void UpdateBounds(Vector3 center, f32 radius) => Data.UpdateBounds(center, radius);

    /// <summary>Another handle to the same mesh; the caller disposes it.</summary>
    public PbrMesh Reference() => new(Data);

    public PbrMesh Clone(string? label = null) => new(Data.Clone(label));
}
