using System.Numerics;
using Client.Renderer.Culling;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Pipelines;
using Client.Renderer.Resources;
using Client.WebGpu;
using Client.Wgsl;
using Common.Assets;
using GlmSharp;
using WebGpuSharp;
using Xunit;

namespace Client.Renderer.Tests;

/// <summary>Runs the meshlet culling on the GPU and checks which triangles of which instances end up in each draw.</summary>
public sealed class MeshletPipelineTests
{
    private static readonly Matrix4x4 ViewProjection =
        ReversedProjection.CreatePerspectiveFieldOfView(MathF.PI / 3, 1, 0.1f, 100);

    [Fact]
    public async Task Draws_hold_the_triangles_in_view_of_each_bucket()
    {
        await using var gpu = await TestGpu.StartAsync();
        // The camera sits at the origin looking down -z. Two single-sided spheres are in view, one is behind it.
        var (vertices, indices) = MeshletBuilderTests.Sphere(24);
        using var single = Draw(gpu.Loader, vertices, indices, doubleSided: false,
            new Vector3(-2, 0, -10), new Vector3(0, 0, 10), new Vector3(2, 0, -10));
        using var doubled = Draw(gpu.Loader, vertices, indices, doubleSided: true, new Vector3(0, 0, -20));

        var drawn = await CullAsync(gpu, single, doubled);

        Assert.Equal(2, drawn.Count);
        var instances = drawn[0].GroupBy(triangle => triangle.Instance).ToDictionary(g => g.Key, g => g.Select(t => t.Corners).ToHashSet());
        Assert.Equal([single.FirstInstance, single.FirstInstance + 2], instances.Keys.Order());
        foreach (var (instance, triangles) in instances)
        {
            // Nothing facing the camera may go; of the far side, at least something must.
            var center = new Vector3(instance == single.FirstInstance ? -2 : 2, 0, -10);
            var facing = Facing(vertices, indices, center);
            Assert.Superset(facing, triangles);
            Assert.True(triangles.Count < indices.Length / 3, "No meshlet on the far side was culled.");
        }

        // Double-sided materials show their back faces, so every triangle stays, each once.
        Assert.Equal(indices.Length / 3, drawn[1].Count);
        Assert.Equal(indices.Length / 3, drawn[1].Distinct().Count());
        Assert.All(drawn[1], triangle => Assert.Equal(doubled.FirstInstance, triangle.Instance));
    }

    [Fact]
    public async Task More_meshlets_than_one_chunk_holds_are_all_drawn()
    {
        await using var gpu = await TestGpu.StartAsync();
        var (vertices, indices) = MeshletBuilderTests.Sphere(100); // 40000 triangles, over 300 meshlets.
        using var draw = Draw(gpu.Loader, vertices, indices, doubleSided: true, new Vector3(0, 0, -5));

        var drawn = Assert.Single(await CullAsync(gpu, draw));

        Assert.Equal(indices.Length / 3, drawn.Distinct().Count());
        Assert.Equal(indices.Length / 3, drawn.Count);
    }

    [Fact]
    public async Task Hidden_meshlets_wait_for_the_second_phase_and_return_when_they_come_into_view()
    {
        await using var gpu = await TestGpu.StartAsync();
        var (vertices, indices) = MeshletBuilderTests.Sphere(24);
        using var sphere = Draw(gpu.Loader, vertices, indices, doubleSided: true, new Vector3(0, 0, -10));
        var all = (uint)indices.Length / 3;
        using var pipeline = new MeshletPipeline(gpu.Loader, MeshletShaders.From(new CompiledShaderManager()));
        using var view = new MeshletView(gpu.Loader, "Test");
        view.Draws.Add(sphere, opaqueTextures: false);
        using var depth = gpu.Device.CreateTexture(new TextureDescriptor
        {
            Size = new Extent3D(100, 60, 1), Format = TextureFormat.Depth32Float, MipLevelCount = 1, SampleCount = 1,
            Dimension = TextureDimension.D2, Usage = TextureUsage.RenderAttachment | TextureUsage.TextureBinding,
        });
        using var depthView = depth.CreateView();

        // There is no depth from before, so everything is drawn first; a wall at 5 m then covers the screen.
        Assert.Equal((all, 0u), await FrameAsync(wallAt: 5));
        // The wall of the frame before hides the sphere, and it is still there.
        Assert.Equal((0u, 0u), await FrameAsync(wallAt: 5));
        // It is gone now: the second look finds the sphere.
        Assert.Equal((0u, all), await FrameAsync(wallAt: null));
        // Nothing hid it last frame; what does now only counts from the next frame on.
        Assert.Equal((all, 0u), await FrameAsync(wallAt: 5));
        Assert.Equal((0u, 0u), await FrameAsync(wallAt: 5));
        // A wall just behind the sphere doesn't hide it.
        Assert.Equal((0u, all), await FrameAsync(wallAt: 11.5f));
        Assert.Equal((all, 0u), await FrameAsync(wallAt: 11.5f));

        // The triangles of the early and late draws, with the depth buffer as if a wall were drawn in between.
        async Task<(uint Early, uint Late)> FrameAsync(float? wallAt)
        {
            var wall = wallAt is { } distance
                ? Vector4.Transform(new Vector4(0, 0, -distance, 1), ViewProjection)
                : new Vector4(0, 0, 0, 1);
            using (var commands = gpu.Device.CreateCommandEncoder())
            {
                pipeline.Cull(commands, gpu.Queue, view, new Frustum(ViewProjection), new Vector4(0, 0, 0, 1), (100, 60), null);
                commands.BeginRenderPass(new RenderPassDescriptor
                {
                    ColorAttachments = [],
                    DepthStencilAttachment = new RenderPassDepthStencilAttachment
                    {
                        View = depthView, DepthLoadOp = LoadOp.Clear, DepthStoreOp = StoreOp.Store,
                        DepthClearValue = wall.Z / wall.W, StencilReadOnly = true,
                    },
                }).Dispose();
                pipeline.CullHidden(commands, gpu.Queue, view, depthView, false, Matrix4x4.Identity, ViewProjection, null);
                commands.FinishAndSubmit(gpu.Queue);
            }

            return ((await gpu.ReadAsync<uint>(view.Arguments))[8] / 3, (await gpu.ReadAsync<uint>(view.LateArguments))[8] / 3);
        }
    }

    [Fact]
    public async Task Transparent_draws_are_listed_apart_from_opaque_ones()
    {
        await using var gpu = await TestGpu.StartAsync();
        var (vertices, indices) = MeshletBuilderTests.Sphere(8);
        using var opaque = Draw(gpu.Loader, vertices, indices, doubleSided: false, new Vector3(0, 0, -10));
        using var glass = Draw(gpu.Loader, vertices, indices, doubleSided: false, new Vector3(0, 0, -5));
        glass.Material.AlphaMode = (uint)AlphaMode.Blend;

        var list = new ViewDrawList();
        list.Build(ViewProjection, Vector3.Zero, [glass, opaque], drawPending: true, []);

        Assert.Equal([opaque], list.Draws);
        Assert.Equal([glass], list.Transparent);
    }

    internal static PbrInstancedMeshBuffer Draw(ResourceManager loader, SceneVertex[] vertices, uint[] indices,
        bool doubleSided, params Vector3[] positions)
    {
        var instances = positions.Select(position =>
        {
            var instance = new PbrGBufferShader.Instance();
            instance.SetTransform(Matrix4x4.CreateTranslation(position));
            return instance;
        });
        var draw = new PbrInstancedMeshBuffer(loader.CreatePbrMesh("sphere", vertices, indices), default, instances)
            { DoubleSided = doubleSided };
        draw.Write();
        return draw;
    }

    /// <summary>The triangles of a mesh at <paramref name="center"/> that show their front to the origin.</summary>
    private static HashSet<(uint, uint, uint)> Facing(SceneVertex[] vertices, uint[] indices, Vector3 center) =>
    [
        .. indices.Chunk(3).Where(corners =>
        {
            var p = corners.Select(i => center + new Vector3(vertices[i].Position.x, vertices[i].Position.y, vertices[i].Position.z)).ToArray();
            return Vector3.Dot(Vector3.Cross(p[1] - p[0], p[2] - p[0]), -p[0]) > 1e-5f;
        }).Select(corners => Turned(corners[0], corners[1], corners[2])),
    ];

    /// <summary>A triangle starting at its lowest index: the builder may start at any corner.</summary>
    private static (uint, uint, uint) Turned(uint a, uint b, uint c) =>
        a < b && a < c ? (a, b, c) : b < c ? (b, c, a) : (c, a, b);

    /// <summary>Per bucket the drawn triangles, with corners as indices into the mesh's own vertices.</summary>
    private static async Task<List<List<(uint Instance, (uint, uint, uint) Corners)>>> CullAsync(TestGpu gpu,
        params PbrInstancedMeshBuffer[] draws)
    {
        using var pipeline = new MeshletPipeline(gpu.Loader, MeshletShaders.From(new CompiledShaderManager()), readable: true);
        using var view = new MeshletView(gpu.Loader, "Test");
        foreach (var draw in draws) view.Draws.Add(draw, opaqueTextures: false);
        using (var commands = gpu.Device.CreateCommandEncoder())
        {
            pipeline.Cull(commands, gpu.Queue, view, new Frustum(ViewProjection), new Vector4(0, 0, 0, 1), null, null);
            commands.FinishAndSubmit(gpu.Queue);
        }

        var arguments = await gpu.ReadAsync<uint>(view.Arguments);
        var indices = await gpu.ReadAsync<uint>(view.Indices);
        var visible = await gpu.ReadAsync<MeshletCullShader.VisibleMeshlet>(view.Visible);
        var meshletData = await gpu.ReadAsync<uint>(gpu.Loader.SceneBuffers.MeshletData.Buffer);

        var buckets = new List<List<(uint, (uint, uint, uint))>>();
        for (var bucket = 0; bucket < view.Draws.Buckets.Length; bucket++)
        {
            var draw = arguments.AsSpan(8 + 5 * bucket, 5).ToArray();
            Assert.Equal([1u, 0u, 0u], [draw[1], draw[3], draw[4]]);
            var firstVertex = draws.First(d => d.DoubleSided == view.Draws.Buckets[bucket].DoubleSided).Mesh.Geometry.Vertices.First;
            buckets.Add(
            [
                .. indices.AsSpan((int)draw[2], (int)draw[0]).ToArray().Chunk(3).Select(corners =>
                    (visible[corners[0] >> 8].Instance, Turned(Vertex(corners[0]), Vertex(corners[1]), Vertex(corners[2])))),
            ]);

            uint Vertex(uint index) => meshletData[visible[index >> 8].FirstVertex + (index & 255)] - firstVertex;
        }

        return buckets;
    }
}
