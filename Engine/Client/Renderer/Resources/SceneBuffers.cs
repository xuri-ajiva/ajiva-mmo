using System.Runtime.InteropServices;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Assets;
using Engine.Interception;
using WebGpuSharp;

namespace Engine.Client.Renderer.Resources;

/// <summary>
/// The storage buffers every opaque mesh draw reads, so a pass binds them once. Meshes are cut into meshlets
/// (<see cref="MeshletBuilder"/>), and each instance names its material.
/// </summary>
[ExcludeFromInterception] // The interceptor can't name the type parameter of a generic local function.
public sealed class SceneBuffers(ResourceManager loader) : IDisposable
{
    public GpuArena<SceneVertex> Vertices { get; } = new(loader, "Scene Vertices", BufferUsage.Storage, 1 << 16);

    /// <summary>
    /// What meshlets are made of: per meshlet a run of indices into <see cref="Vertices"/>, and one of triangles, each
    /// three 8-bit places in the first run. One buffer, because shaders may only bind eight.
    /// </summary>
    public GpuArena<u32> MeshletData { get; } = new(loader, "Scene Meshlet Data", BufferUsage.Storage, 1 << 17);

    /// <summary>Their ranges are places in <see cref="MeshletData"/>.</summary>
    public GpuArena<Meshlet> Meshlets { get; } =
        new(loader, "Scene Meshlets", BufferUsage.Storage, 1 << 10);

    /// <summary>Per mesh, its runs of <see cref="Meshlets"/>.</summary>
    public GpuArena<MeshletRun> MeshletRuns { get; } =
        new(loader, "Scene Meshlet Runs", BufferUsage.Storage, 1 << 10);

    public GpuArena<SceneInstance> Instances { get; } =
        new(loader, "Scene Instances", BufferUsage.Storage, 1 << 12);

    public GpuArena<PbrMaterial> Materials { get; } =
        new(loader, "Scene Materials", BufferUsage.Storage, 1 << 10);

    /// <summary>Per-vertex bone indices and weights for rigged meshes.</summary>
    public GpuArena<SkinVertex> SkinVertices { get; } =
        new(loader, "Scene Skin Vertices", BufferUsage.Storage, 1 << 12);

    /// <summary>Uploads a mesh. Any thread; <paramref name="mesh"/> is rewritten with places in these buffers.</summary>
    public MeshGeometry Upload(ReadOnlySpan<SceneVertex> vertices, MeshletMesh mesh) => Upload(vertices, [], mesh);

    /// <summary>Uploads a mesh whose vertices are in two places.</summary>
    public MeshGeometry Upload(ReadOnlySpan<SceneVertex> vertices, ReadOnlySpan<SceneVertex> moreVertices, MeshletMesh mesh)
    {
        var count = (u32)(vertices.Length + moreVertices.Length);
        var range = new GeometryRange(Vertices.Allocate(count), count);
        Vertices.Write(range.First, vertices);
        if (!moreVertices.IsEmpty) Vertices.Write(range.First + (u32)vertices.Length, moreVertices);
        return Upload(range, mesh, deforms: false);
    }

    /// <param name="vertices">The mesh's, freed if this fails.</param>
    /// <param name="mesh">Rewritten with places in these buffers.</param>
    private MeshGeometry Upload(GeometryRange vertices, MeshletMesh mesh, bool deforms)
    {
        var geometry = new MeshGeometry(vertices, default, default, default, mesh.MostDrawn, mesh.Center, mesh.Radius,
            mesh.HalfExtents, deforms);
        try
        {
            foreach (ref var vertex in mesh.Vertices.AsSpan()) vertex += vertices.First;
            var firstTriangle = (u32)mesh.Vertices.Length;
            var data = new GeometryRange(MeshletData.Allocate(firstTriangle + (u32)mesh.Triangles.Length),
                firstTriangle + (u32)mesh.Triangles.Length);
            geometry = geometry with { MeshletData = data };
            MeshletData.Write(data.First, mesh.Vertices);
            MeshletData.Write(data.First + firstTriangle, mesh.Triangles);
            foreach (ref var meshlet in mesh.Meshlets.AsSpan())
            {
                meshlet.FirstVertex += data.First;
                meshlet.FirstTriangle += data.First + firstTriangle;
            }

            var meshlets = new GeometryRange(
                Meshlets.Allocate(MemoryMarshal.Cast<CookedMeshlet, Meshlet>(mesh.Meshlets)), (u32)mesh.Meshlets.Length);
            geometry = geometry with { Meshlets = meshlets };
            foreach (ref var run in mesh.Runs.AsSpan()) run.FirstMeshlet += meshlets.First;
            return geometry with
            {
                Runs = new GeometryRange(MeshletRuns.Allocate(MemoryMarshal.Cast<CookedMeshletRun, MeshletRun>(mesh.Runs)),
                    (u32)mesh.Runs.Length),
            };
        }
        catch
        {
            Free(geometry);
            throw;
        }
    }

    /// <summary>
    /// Allocates a private vertex, meshlet-data, and meshlet slice for one animated instance of a rigged mesh, without
    /// mutating <paramref name="template"/>. Vertices are copied from <paramref name="restVerticesRange"/> on the GPU
    /// or written on the first skinning dispatch.
    /// </summary>
    public MeshGeometry AllocateSkinnedInstance(u32 vertexCount, MeshletMesh template)
    {
        var mesh = template with
        {
            Meshlets = [.. template.Meshlets], Runs = [.. template.Runs], Vertices = [.. template.Vertices],
        };
        foreach (ref var meshlet in mesh.Meshlets.AsSpan()) meshlet.ConeCutoff = 2f;
        return Upload(new GeometryRange(Vertices.Allocate(vertexCount), vertexCount), mesh, deforms: true);
    }

    public GeometryRange UploadSkinVertices(ReadOnlySpan<SkinVertex> skinVertices) =>
        new(SkinVertices.Allocate(skinVertices), (u32)skinVertices.Length);

    public void FreeSkinVertices(GeometryRange range)
    {
        if (range.Count > 0) SkinVertices.Free(range.First, range.Count);
    }

    /// <summary>Returns a mesh's ranges, see <see cref="GpuArena{T}.Free"/>.</summary>
    public void Free(in MeshGeometry geometry)
    {
        Free(Vertices, geometry.Vertices);
        Free(MeshletData, geometry.MeshletData);
        Free(Meshlets, geometry.Meshlets);
        Free(MeshletRuns, geometry.Runs);

        static void Free<T>(GpuArena<T> arena, GeometryRange range) where T : unmanaged
        {
            if (range.Count > 0) arena.Free(range.First, range.Count);
        }
    }

    public void Dispose()
    {
        Vertices.Dispose();
        MeshletData.Dispose();
        Meshlets.Dispose();
        MeshletRuns.Dispose();
        Instances.Dispose();
        Materials.Dispose();
        SkinVertices.Dispose();
    }
}
