using Client.Wgsl;
using Interception;
using WebGpuSharp;

namespace Client.Renderer.Resources;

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

    public GpuArena<SceneInstance> Instances { get; } =
        new(loader, "Scene Instances", BufferUsage.Storage, 1 << 12);

    public GpuArena<PbrMaterial> Materials { get; } =
        new(loader, "Scene Materials", BufferUsage.Storage, 1 << 10);

    /// <summary>Per-vertex bone indices and weights for rigged meshes.</summary>
    public GpuArena<SkinVertex> SkinVertices { get; } =
        new(loader, "Scene Skin Vertices", BufferUsage.Storage, 1 << 12);

    /// <summary>Uploads a mesh. Any thread; <paramref name="mesh"/> is rewritten with places in these buffers.</summary>
    public MeshGeometry Upload(ReadOnlySpan<SceneVertex> vertices, MeshletMesh mesh)
    {
        GeometryRange vertexRange = default, dataRange = default;
        try
        {
            vertexRange = new GeometryRange(Vertices.Allocate(vertices), (u32)vertices.Length);
            foreach (ref var vertex in mesh.Vertices.AsSpan()) vertex += vertexRange.First;
            var firstTriangle = (u32)mesh.Vertices.Length;
            dataRange = new GeometryRange(MeshletData.Allocate(firstTriangle + (u32)mesh.Triangles.Length),
                firstTriangle + (u32)mesh.Triangles.Length);
            MeshletData.Write(dataRange.First, mesh.Vertices);
            MeshletData.Write(dataRange.First + firstTriangle, mesh.Triangles);
            foreach (ref var meshlet in mesh.Meshlets.AsSpan())
            {
                meshlet.FirstVertex += dataRange.First;
                meshlet.FirstTriangle += dataRange.First + firstTriangle;
            }

            var meshletRange = new GeometryRange(Meshlets.Allocate(mesh.Meshlets), (u32)mesh.Meshlets.Length);
            return new MeshGeometry(vertexRange, dataRange, meshletRange, (u32)mesh.Triangles.Length, mesh.Center,
                mesh.Radius, mesh.HalfExtents);
        }
        catch
        {
            Free(new MeshGeometry(vertexRange, dataRange, default, 0, default, 0, default));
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
        GeometryRange vertexRange = default, dataRange = default;
        try
        {
            vertexRange = new GeometryRange(Vertices.Allocate(vertexCount), vertexCount);
            var vertices = new u32[template.Vertices.Length];
            for (var i = 0; i < vertices.Length; i++) vertices[i] = template.Vertices[i] + vertexRange.First;

            var firstTriangle = (u32)vertices.Length;
            dataRange = new GeometryRange(MeshletData.Allocate(firstTriangle + (u32)template.Triangles.Length),
                firstTriangle + (u32)template.Triangles.Length);
            MeshletData.Write(dataRange.First, vertices);
            MeshletData.Write(dataRange.First + firstTriangle, template.Triangles);

            var meshlets = new Meshlet[template.Meshlets.Length];
            for (var i = 0; i < meshlets.Length; i++)
            {
                var m = template.Meshlets[i];
                m.FirstVertex += dataRange.First;
                m.FirstTriangle += dataRange.First + firstTriangle;
                m.ConeCutoff = 2f;
                meshlets[i] = m;
            }

            var meshletRange = new GeometryRange(Meshlets.Allocate(meshlets), (u32)meshlets.Length);
            return new MeshGeometry(vertexRange, dataRange, meshletRange, (u32)template.Triangles.Length,
                template.Center, template.Radius, template.HalfExtents);
        }
        catch
        {
            Free(new MeshGeometry(vertexRange, dataRange, default, 0, default, 0, default));
            throw;
        }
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
        Instances.Dispose();
        Materials.Dispose();
        SkinVertices.Dispose();
    }
}
