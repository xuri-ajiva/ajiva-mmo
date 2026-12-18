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

    /// <summary>Indices into <see cref="Vertices"/>, a run per meshlet.</summary>
    public GpuArena<u32> MeshletVertices { get; } =
        new(loader, "Scene Meshlet Vertices", BufferUsage.Storage, 1 << 16);

    /// <summary>Three 8-bit indices into the meshlet's run of <see cref="MeshletVertices"/> per triangle.</summary>
    public GpuArena<u32> Triangles { get; } = new(loader, "Scene Triangles", BufferUsage.Storage, 1 << 17);

    /// <summary>Their ranges are places in <see cref="MeshletVertices"/> and <see cref="Triangles"/>.</summary>
    public GpuArena<MeshletCullShader.Meshlet> Meshlets { get; } =
        new(loader, "Scene Meshlets", BufferUsage.Storage, 1 << 10);

    public GpuArena<PbrGBufferShader.Instance> Instances { get; } =
        new(loader, "Scene Instances", BufferUsage.Storage, 1 << 12);

    public GpuArena<PbrGBufferShader.PbrMaterial> Materials { get; } =
        new(loader, "Scene Materials", BufferUsage.Storage, 1 << 10);

    /// <summary>Uploads a mesh. Any thread; <paramref name="mesh"/> is rewritten with places in these buffers.</summary>
    public MeshGeometry Upload(ReadOnlySpan<SceneVertex> vertices, MeshletMesh mesh)
    {
        GeometryRange vertexRange = default, meshletVertexRange = default, triangleRange = default;
        try
        {
            vertexRange = new GeometryRange(Vertices.Allocate(vertices), (u32)vertices.Length);
            foreach (ref var vertex in mesh.Vertices.AsSpan()) vertex += vertexRange.First;
            meshletVertexRange = new GeometryRange(MeshletVertices.Allocate(mesh.Vertices), (u32)mesh.Vertices.Length);
            triangleRange = new GeometryRange(Triangles.Allocate(mesh.Triangles), (u32)mesh.Triangles.Length);
            foreach (ref var meshlet in mesh.Meshlets.AsSpan())
            {
                meshlet.FirstVertex += meshletVertexRange.First;
                meshlet.FirstTriangle += triangleRange.First;
            }

            var meshletRange = new GeometryRange(Meshlets.Allocate(mesh.Meshlets), (u32)mesh.Meshlets.Length);
            return new MeshGeometry(vertexRange, meshletVertexRange, triangleRange, meshletRange, mesh.Center,
                mesh.Radius);
        }
        catch
        {
            Free(new MeshGeometry(vertexRange, meshletVertexRange, triangleRange, default, default, 0));
            throw;
        }
    }

    /// <summary>Returns a mesh's ranges, see <see cref="GpuArena{T}.Free"/>.</summary>
    public void Free(in MeshGeometry geometry)
    {
        Free(Vertices, geometry.Vertices);
        Free(MeshletVertices, geometry.MeshletVertices);
        Free(Triangles, geometry.Triangles);
        Free(Meshlets, geometry.Meshlets);

        static void Free<T>(GpuArena<T> arena, GeometryRange range) where T : unmanaged
        {
            if (range.Count > 0) arena.Free(range.First, range.Count);
        }
    }

    public void Dispose()
    {
        Vertices.Dispose();
        MeshletVertices.Dispose();
        Triangles.Dispose();
        Meshlets.Dispose();
        Instances.Dispose();
        Materials.Dispose();
    }
}
