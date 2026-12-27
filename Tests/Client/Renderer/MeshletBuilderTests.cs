using System.Numerics;
using Engine.Client.Renderer.Resources;
using Engine.Common.Core.Assets;
using GlmSharp;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class MeshletBuilderTests
{
    /// <summary>A sphere of <paramref name="rings"/> by twice as many segments, wound so that it shows its outside.</summary>
    internal static (SceneVertex[] Vertices, uint[] Indices) Sphere(int rings, float radius = 1)
    {
        var segments = rings * 2;
        var vertices = new List<SceneVertex>();
        for (var ring = 0; ring <= rings; ring++)
        for (var segment = 0; segment <= segments; segment++)
        {
            var (sinTheta, cosTheta) = MathF.SinCos(MathF.PI * ring / rings);
            var (sinPhi, cosPhi) = MathF.SinCos(MathF.Tau * segment / segments);
            var normal = new vec3(sinTheta * cosPhi, cosTheta, sinTheta * sinPhi);
            vertices.Add(new SceneVertex { Position = normal * radius, Normal = normal, Tangent = new vec4(1, 0, 0, 1) });
        }

        var indices = new List<uint>();
        for (var ring = 0; ring < rings; ring++)
        for (var segment = 0; segment < segments; segment++)
        {
            var a = (uint)(ring * (segments + 1) + segment);
            var b = a + (uint)segments + 1;
            indices.AddRange([a, a + 1, b, a + 1, b + 1, b]);
        }

        return ([.. vertices], [.. indices]);
    }

    [Fact]
    public void Meshlets_hold_every_triangle_once_within_the_limits()
    {
        var (vertices, indices) = Sphere(40);
        var mesh = MeshletBuilder.Build(vertices, indices);

        Assert.Equal(Triangles(indices), Triangles(Unpack(mesh)));
        Assert.True(mesh.Meshlets.Length > 1);
        Assert.All(mesh.Meshlets, meshlet => Assert.InRange(meshlet.TriangleCount, 1u, (uint)MeshletPacker.MaxTriangles));
    }

    [Fact]
    public void Triangles_without_shared_vertices_close_a_meshlet_at_the_vertex_limit()
    {
        var vertices = new SceneVertex[300];
        for (var i = 0; i < vertices.Length; i++) vertices[i].Position = new vec3(i, i % 3, 0);
        uint[] indices = [.. Enumerable.Range(0, vertices.Length).Select(i => (uint)i)];
        var mesh = MeshletBuilder.Build(vertices, indices);

        Assert.Equal(Triangles(indices), Triangles(Unpack(mesh)));
        Assert.Equal([64u, 36u], mesh.Meshlets.Select(meshlet => meshlet.TriangleCount));
    }

    [Fact]
    public void Cone_rejects_a_meshlet_only_when_every_triangle_faces_away()
    {
        var (vertices, indices) = Sphere(24);
        var mesh = MeshletBuilder.Build(vertices, indices);
        var drawn = Unpack(mesh);
        var random = new Random(7);
        var rejected = 0;
        for (var i = 0; i < 200; i++)
        {
            var eye = Vector3.Normalize(new Vector3(random.NextSingle() - .5f, random.NextSingle() - .5f,
                random.NextSingle() - .5f)) * (1.1f + random.NextSingle() * 10);
            var first = 0;
            foreach (var meshlet in mesh.Meshlets)
            {
                var toMeshlet = meshlet.Center - eye;
                // The test of MeshletCullShader.
                var rejects = Vector3.Dot(toMeshlet, meshlet.ConeAxis) >=
                              meshlet.ConeCutoff * toMeshlet.Length() + meshlet.Radius;
                if (rejects)
                {
                    rejected++;
                    for (var triangle = 0; triangle < meshlet.TriangleCount; triangle++)
                        Assert.False(FacesEye(first + triangle, eye), $"Triangle {first + triangle} faces {eye}.");
                }

                first += (int)meshlet.TriangleCount;
            }
        }

        Assert.True(rejected > mesh.Meshlets.Length * 200 / 10, $"Only {rejected} meshlets were rejected.");

        bool FacesEye(int triangle, Vector3 eye)
        {
            var (a, b, c) = (Corner(0), Corner(1), Corner(2));
            return Vector3.Dot(Vector3.Cross(b - a, c - a), eye - a) > 1e-6f;
            Vector3 Corner(int corner) => ToVector(vertices[drawn[triangle * 3 + corner]].Position);
        }
    }

    [Fact]
    public void Spheres_hold_their_vertices()
    {
        var (vertices, indices) = Sphere(24, radius: 3);
        var mesh = MeshletBuilder.Build(vertices, indices);

        Assert.All(vertices, vertex => Assert.InRange(Vector3.Distance(mesh.Center, ToVector(vertex.Position)), 0, mesh.Radius + 1e-4f));
        for (var i = 0; i < mesh.Meshlets.Length; i++)
        {
            var meshlet = mesh.Meshlets[i];
            var end = i + 1 < mesh.Meshlets.Length ? mesh.Meshlets[i + 1].FirstVertex : (uint)mesh.Vertices.Length;
            foreach (var vertex in mesh.Vertices.AsSpan((int)meshlet.FirstVertex, (int)(end - meshlet.FirstVertex)))
                Assert.InRange(Vector3.Distance(meshlet.Center, ToVector(vertices[vertex].Position)), 0,
                    meshlet.Radius + 1e-4f);
        }
    }

    [Fact]
    public void Meshlets_of_a_connected_surface_are_compact_patches()
    {
        var (vertices, indices) = Sphere(40);
        var mesh = MeshletBuilder.Build(vertices, indices);

        // A patch with 1/50 of the sphere's area is a disc of radius 0.28 if it is round; the sphere's own order gives
        // bands around it, radius 1.
        Assert.InRange(mesh.Meshlets.Average(meshlet => meshlet.Radius), 0.2f, 0.45f);
        Assert.InRange(mesh.Meshlets.Length, 50, 65);
    }

    [Fact]
    public void Triangles_start_at_the_vertex_of_their_own_number()
    {
        var (vertices, indices) = Sphere(40);
        var mesh = MeshletBuilder.Build(vertices, indices);

        foreach (var meshlet in mesh.Meshlets)
            for (var i = 0u; i < meshlet.TriangleCount; i++)
                Assert.Equal(i, mesh.Triangles[meshlet.FirstTriangle + i] & 255);
        // The extra vertices that takes should stay few.
        Assert.InRange(mesh.Vertices.Length, mesh.Triangles.Length, mesh.Triangles.Length * 1.1);
    }

    [Fact]
    public void Degenerate_triangles_are_kept()
    {
        var vertices = new SceneVertex[3];
        vertices[1].Position = new vec3(1, 0, 0);
        uint[] indices = [0, 0, 1, 2, 2, 2];
        Assert.Equal(Triangles(indices), Triangles(Unpack(MeshletBuilder.Build(vertices, indices))));
    }

    private static IEnumerable<(uint, uint, uint)> Triangles(uint[] indices) =>
        indices.Chunk(3).Select(corners =>
        {
            // Which corner comes first is up to the builder; the winding isn't.
            var first = Array.IndexOf(corners, corners.Min());
            return (corners[first], corners[(first + 1) % 3], corners[(first + 2) % 3]);
        }).Order();

    private static uint[] Unpack(MeshletMesh mesh) =>
    [
        .. mesh.Meshlets.SelectMany(meshlet => Enumerable.Range(0, (int)meshlet.TriangleCount * 3).Select(corner =>
            mesh.Vertices[meshlet.FirstVertex +
                          (mesh.Triangles[meshlet.FirstTriangle + corner / 3] >> (corner % 3 * 8) & 255)])),
    ];

    private static Vector3 ToVector(vec3 v) => new(v.x, v.y, v.z);
}
