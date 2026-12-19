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
    public GpuArena<MeshletCullShader.Meshlet> Meshlets { get; } =
        new(loader, "Scene Meshlets", BufferUsage.Storage, 1 << 10);

    public GpuArena<PbrGBufferShader.Instance> Instances { get; } =
        new(loader, "Scene Instances", BufferUsage.Storage, 1 << 12);

    public GpuArena<PbrGBufferShader.PbrMaterial> Materials { get; } =
        new(loader, "Scene Materials", BufferUsage.Storage, 1 << 10);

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
                mesh.Radius);
        }
        catch
        {
            Free(new MeshGeometry(vertexRange, dataRange, default, 0, default, 0));
            throw;
        }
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
    }
}
