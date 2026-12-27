using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Common.Assets;

public sealed class MeshLevelsTests
{
    private static readonly MeshSource Ball = BumpyBall(120);
    private static readonly MeshletMesh Levels = MeshLevels.Build(Ball).Mesh;

    /// <summary>A closed surface with details of several sizes and a texture seam. Its triangles show their outside.</summary>
    internal static MeshSource BumpyBall(i32 rings, f32 bumps = 0.05f)
    {
        var segments = rings * 2;
        List<Vector3> positions = [], normals = [];
        List<Vector2> texCoords = [];
        for (var ring = 0; ring <= rings; ring++)
        for (var segment = 0; segment <= segments; segment++)
        {
            // The last segment lies exactly on the first, and all of a pole's vertices on each other.
            var (sinPhi, cosPhi) = MathF.SinCos(MathF.Tau * (segment % segments) / segments);
            var (sinTheta, cosTheta) = ring % rings == 0 ? (0, ring == 0 ? 1f : -1f) : MathF.SinCos(MathF.PI * ring / rings);
            var normal = new Vector3(sinTheta * cosPhi, cosTheta, sinTheta * sinPhi);
            var height = MathF.Sin(normal.X * 7) * MathF.Sin(normal.Y * 9 + 1) + MathF.Sin(normal.Z * 31) * 0.1f;
            positions.Add(normal * (1 + bumps * height));
            normals.Add(normal);
            texCoords.Add(new Vector2((f32)segment / segments, (f32)ring / rings));
        }

        List<u32> indices = [];
        for (var ring = 0; ring < rings; ring++)
        for (var segment = 0; segment < segments; segment++)
        {
            var a = (u32)(ring * (segments + 1) + segment);
            var b = a + (u32)segments + 1;
            if (ring > 0) indices.AddRange([a, a + 1, b]);
            if (ring < rings - 1) indices.AddRange([a + 1, b + 1, b]);
        }

        return new MeshSource
        {
            Name = "ball", Positions = [.. positions], Normals = [.. normals], TexCoords0 = [.. texCoords],
            TexCoords1 = [.. texCoords], Indices = [.. indices],
        };
    }

    /// <summary>The meshlets a view draws, by the rule of the renderer's MeshletCullShader.</summary>
    internal static IEnumerable<CookedMeshlet> Drawn(MeshletMesh mesh, Vector3 eye, f32 lodScale) =>
        mesh.Meshlets.Where(m => Unseen(eye, lodScale, m.LodCenter, m.LodRadius, m.Error) &&
                                 !Unseen(eye, lodScale, m.ParentCenter, m.ParentRadius, m.ParentError));

    private static bool Unseen(Vector3 eye, f32 lodScale, Vector3 center, f32 radius, f32 error) =>
        error * lodScale <= MathF.Max(Vector3.Distance(eye, center) - radius, 0);

    internal static List<(u32 A, u32 B, u32 C)> Triangles(MeshletMesh mesh, IEnumerable<CookedMeshlet> meshlets) =>
    [
        .. meshlets.SelectMany(meshlet => Enumerable.Range((i32)meshlet.FirstTriangle, (i32)meshlet.TriangleCount).Select(t =>
        {
            var corners = mesh.Triangles[t];
            return (Vertex(corners & 255), Vertex(corners >> 8 & 255), Vertex(corners >> 16 & 255));
            u32 Vertex(u32 place) => mesh.Vertices[meshlet.FirstVertex + place];
        })),
    ];

    /// <summary>Checks that every edge has one triangle on each side, so there is neither a gap nor anything twice.</summary>
    private static void AssertClosed(Vector3[] positions, List<(u32 A, u32 B, u32 C)> triangles)
    {
        var edges = new Dictionary<(Vector3, Vector3), i32>();
        foreach (var (a, b, c) in triangles)
        {
            Count(positions[a], positions[b]);
            Count(positions[b], positions[c]);
            Count(positions[c], positions[a]);
        }

        Assert.All(edges, edge => Assert.Equal(edge.Value, edges.GetValueOrDefault((edge.Key.Item2, edge.Key.Item1))));
        Assert.DoesNotContain(edges, edge => edge.Value != 1);

        void Count(Vector3 from, Vector3 to) => edges[(from, to)] = edges.GetValueOrDefault((from, to)) + 1;
    }

    [Fact]
    public void Any_view_draws_a_closed_surface()
    {
        AssertClosed(Ball.Positions, Triangles(Levels, Levels.Meshlets.Where(m => m.Level == 0)));
        var random = new Random(3);
        var mixed = 0;
        for (var i = 0; i < 60; i++)
        {
            var direction = Vector3.Normalize(new Vector3(random.NextSingle() - .5f, random.NextSingle() - .5f, random.NextSingle() - .5f));
            var eye = direction * (1.05f + MathF.Pow(random.NextSingle(), 3) * 40);
            var drawn = Drawn(Levels, eye, lodScale: MathF.Pow(10, 1 + random.NextSingle() * 3)).ToList();
            if (drawn.Select(m => m.Level).Distinct().Count() > 1) mixed++;
            AssertClosed(Ball.Positions, Triangles(Levels, drawn));
        }

        Assert.True(mixed > 15, $"Only {mixed} views had several levels, so the edges between them were hardly tested.");
    }

    [Fact]
    public void Errors_grow_and_spheres_nest_from_level_to_level()
    {
        Assert.All(Levels.Meshlets, m =>
        {
            Assert.True(m.ParentError >= m.Error);
            if (m.Level > 0) // An original meshlet comes from no group.
                Assert.InRange(Vector3.Distance(m.ParentCenter, m.LodCenter) + m.LodRadius, 0, m.ParentRadius * (1 + 1e-5f));
            Assert.Equal(m.Level == 0, m.Error == 0);
        });
        Assert.Contains(Levels.Meshlets, m => m.ParentError == CookedMeshlet.NeverReplaced);
    }

    [Fact]
    public void A_view_that_allows_no_error_draws_the_original()
    {
        var drawn = Triangles(Levels, Drawn(Levels, new Vector3(0, 0, 50), lodScale: 1e12f));

        Assert.Equal(Sorted(Ball.Indices.Chunk(3).Select(c => (c[0], c[1], c[2]))), Sorted(drawn));
        Assert.Equal((u32)Ball.Indices.Length / 3, Levels.MostDrawn);

        static IEnumerable<(u32, u32, u32)> Sorted(IEnumerable<(u32 A, u32 B, u32 C)> triangles) => triangles.Select(t =>
            t.A < t.B && t.A < t.C ? t : t.B < t.C ? (t.B, t.C, t.A) : (t.C, t.A, t.B)).Order();
    }

    [Fact]
    public void Distance_leaves_few_triangles_that_are_near_the_original()
    {
        const f32 pixelsPerRadian = 1000;
        var last = Ball.Indices.Length / 3;
        foreach (var distance in (f32[])[5, 20, 80])
        {
            var drawn = Triangles(Levels, Drawn(Levels, new Vector3(0, 0, distance), pixelsPerRadian));
            Assert.True(drawn.Count < last, $"{drawn.Count} triangles from {distance} m, {last} from nearer.");
            last = drawn.Count;
        }

        // 25 pixels wide, and as coarse as it gets: a single meshlet.
        Assert.InRange(last, 4, MeshletPacker.MaxTriangles);

        // The bumps are 5% high, so a smooth ball is off by that much at most.
        var smooth = BumpyBall(60, bumps: 0);
        var levels = MeshLevels.Build(smooth).Mesh;
        var coarse = Triangles(levels, Drawn(levels, new Vector3(0, 0, 21), pixelsPerRadian));
        Assert.True(coarse.Count < smooth.Indices.Length / 3 / 4, $"{coarse.Count} triangles");
        Assert.All(coarse, t =>
        {
            var middle = (smooth.Positions[t.A] + smooth.Positions[t.B] + smooth.Positions[t.C]) / 3;
            Assert.InRange(1 - middle.Length(), -0.001f, 0.04f); // One pixel is 0.02 m there.
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_texture_of_a_flat_mesh_does_not_slide_either(bool secondSet)
    {
        // Its shape allows two triangles, but the texture is bent.
        const i32 side = 100;
        List<Vector3> positions = [];
        List<Vector2> texCoords = [];
        List<u32> indices = [];
        for (var y = 0; y <= side; y++)
        for (var x = 0; x <= side; x++)
        {
            positions.Add(new Vector3(x, y, 0) / side);
            texCoords.Add(new Vector2(x + 5 * MathF.Sin(y * 0.1f), y) / side);
            if (x == side || y == side) continue;
            var a = (u32)(y * (side + 1) + x);
            indices.AddRange([a, a + 1, a + side + 1, a + 1, a + side + 2, a + side + 1]);
        }

        var mesh = new MeshSource
        {
            Name = "cloth", Positions = [.. positions], Normals = [.. positions.Select(_ => Vector3.UnitZ)],
            TexCoords0 = secondSet ? [.. positions.Select(p => new Vector2(p.X, p.Y))] : [.. texCoords],
            TexCoords1 = secondSet ? [.. texCoords] : null, Indices = [.. indices],
        };
        var levels = MeshLevels.Build(mesh).Mesh;
        foreach (var allowed in (f32[])[0.002f, 0.01f])
        {
            var drawn = Triangles(levels, Drawn(levels, new Vector3(0.5f, 0.5f, 1000), 1000 / allowed));
            Assert.True(drawn.Count < indices.Count / 3 / 2);
            var slides = drawn.Select(t =>
            {
                var middle = (positions[(i32)t.A] + positions[(i32)t.B] + positions[(i32)t.C]) / 3 * side;
                var right = new Vector2(middle.X + 5 * MathF.Sin(middle.Y * 0.1f), middle.Y) / side;
                return Vector2.Distance(right, (texCoords[(i32)t.A] + texCoords[(i32)t.B] + texCoords[(i32)t.C]) / 3);
            }).Order().ToList();
            Assert.InRange(slides[slides.Count * 9 / 10], 0, allowed);
            Assert.InRange(slides[^1], 0, allowed * 3);
        }
    }

    [Fact]
    public void Runs_cover_the_meshlets_of_one_level_each()
    {
        var next = 0u;
        foreach (var run in Levels.Runs)
        {
            Assert.Equal(next, run.FirstMeshlet);
            Assert.InRange(run.MeshletCount, 1u, CookedMeshletRun.MaxMeshlets);
            var meshlets = Levels.Meshlets.AsSpan((i32)run.FirstMeshlet, (i32)run.MeshletCount).ToArray();
            Assert.Single(meshlets.Select(m => m.Level).Distinct());
            Assert.Equal((meshlets.Min(m => m.Error), meshlets.Max(m => m.ParentError)), (run.MinError, run.MaxParentError));
            Assert.All(meshlets, m =>
            {
                Assert.InRange(Vector3.Distance(run.Center, m.Center) + m.Radius, 0, run.Radius * (1 + 1e-5f));
                Assert.InRange(Vector3.Distance(run.Center, m.ParentCenter) + m.ParentRadius, 0, run.Radius * (1 + 1e-5f));
            });
            next += run.MeshletCount;
        }

        Assert.Equal((u32)Levels.Meshlets.Length, next);
    }

    [Fact]
    public void Triangles_start_at_the_vertex_of_their_own_number()
    {
        foreach (var meshlet in Levels.Meshlets)
            for (var i = 0u; i < meshlet.TriangleCount; i++)
                Assert.Equal(i, Levels.Triangles[meshlet.FirstTriangle + i] & 255);
    }

    [Fact]
    public void The_coarse_part_can_be_drawn_alone()
    {
        var (mesh, detail, error) = MeshLevels.Build(Ball, split: true);

        Assert.InRange(mesh.Meshlets.Take(detail).Sum(m => m.TriangleCount), 1, Ball.Indices.Length / 3 * 0.35);
        Assert.All(mesh.Meshlets.Take(detail), m => Assert.True(m.ParentError > error));
        Assert.All(mesh.Meshlets.Skip(detail), m => Assert.True(m.ParentError <= error));
        AssertClosed(Ball.Positions, Triangles(mesh, mesh.Meshlets.Take(detail).Where(m => m.Error <= error)));
        Assert.DoesNotContain(mesh.Runs, run => run.FirstMeshlet < detail && run.FirstMeshlet + run.MeshletCount > detail);
    }

    [Fact]
    public void Odd_meshes_keep_their_triangles()
    {
        var flat = new MeshSource
        {
            Name = "one point", Positions = [Vector3.One, Vector3.One, Vector3.One], Normals = [default, default, default],
            Indices = [0, 1, 2, 0, 0, 1],
        };
        Assert.Equal(2, Triangles(MeshLevels.Build(flat).Mesh, MeshLevels.Build(flat).Mesh.Meshlets).Count);

        // Nothing here is connected.
        var random = new Random(5);
        Vector3[] soup = [.. Enumerable.Range(0, 3000).Select(i => new Vector3(i / 3 % 10, i / 30 % 10, i / 300) +
            new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle()) * 0.3f)];
        var mesh = MeshLevels.Build(new MeshSource
        {
            Name = "soup", Positions = soup, Normals = new Vector3[soup.Length], Indices = [.. Enumerable.Range(0, soup.Length).Select(i => (u32)i)],
        }).Mesh;
        Assert.Equal(1000, Triangles(mesh, mesh.Meshlets.Where(m => m.Level == 0)).Count);
    }
}
