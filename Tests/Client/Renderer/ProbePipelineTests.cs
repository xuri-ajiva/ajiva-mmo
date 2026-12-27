using Engine.Client.Renderer;
using System.Numerics;
using Engine.Client.Renderer.Culling;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Pipelines;
using Engine.Client.Renderer.Shadows;
using Engine.Client.Renderer.VirtualFramebuffers;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Assets;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class ProbePipelineTests
{
    private static readonly LevelProbe Hall = Probe("Hall", 0), Yard = Probe("Yard", 1000);

    private readonly List<Vector3> _positions = [];
    private readonly SceneLights _lights = new();
    private Sun _sun = new();

    [Theory]
    [InlineData(3, 1, true)]
    [InlineData(3, 3, false)] // Reaches out of the box's end.
    [InlineData(-6, 1, false)]
    [InlineData(0, 9, false)] // The box is inside of it.
    public void Only_what_is_completely_inside_of_a_probes_box_counts_as_inside(float along, float half, bool inside)
    {
        // Turned by a quarter, the box is long in z.
        var probe = new LevelProbe("Turned", new Vector3(10, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), new Vector3(10, 4, 4));
        var middle = new Vector3(10, 0, along);

        Assert.Equal(inside, ProbePipeline.IsInside(probe, middle - new Vector3(half), middle + new Vector3(half)));
    }

    [Fact]
    public async Task A_probe_gets_a_coarse_picture_first_and_a_sharp_one_once_nothing_it_sees_is_on_its_way()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var pipelines = new Pipelines(gpu);
        var probes = pipelines.Probes;
        probes.SetProbes(gpu.Queue, [Hall], []);

        Update(gpu, pipelines, uploading: true);
        Assert.Equal((0, 1), (probes.ActiveCount, probes.Waiting));

        Update(gpu, pipelines);
        Assert.Equal((1, 1), (probes.ActiveCount, probes.Waiting));

        Look(probes, false); // Only tells the loader what it needs.
        Update(gpu, pipelines);
        Assert.Equal(1, probes.Waiting);
        Look(probes, true);
        Update(gpu, pipelines);
        Assert.Equal(1, probes.Waiting);
        Look(probes, false);
        Update(gpu, pipelines);
        Assert.Equal((1, 0), (probes.ActiveCount, probes.Waiting));
        Assert.Equal(0, Look(probes));
    }

    [Fact]
    public async Task The_picture_that_stays_is_made_once_the_lights_nearby_have_come_on()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var pipelines = new Pipelines(gpu);
        var probes = pipelines.Probes;
        LevelLight[] lamps = [new("Lamp", LevelLightKind.Point, new Vector3(0, 0, -5), -Vector3.UnitY, Vector3.One, 1, 5)];
        probes.SetProbes(gpu.Queue, [Hall, Yard], lamps);
        _lights.SetLevelLights(lamps);
        ShadowFrame(0);
        for (var i = 0; i < 6; i++)
        {
            Look(probes, false, false);
            Update(gpu, pipelines);
        }

        Assert.Equal((2, 1), (probes.ActiveCount, probes.Waiting));
        Look(probes, false);
        Assert.Equal([Hall.Position], _positions);

        ShadowFrame(1);
        Update(gpu, pipelines);
        Assert.Equal(0, probes.Waiting);

        void ShadowFrame(float seconds) => pipelines.LightShadows.Update(new LightShadows(), 1, _lights.Points, [], true, [],
            new Frustum(Matrix4x4.CreateLookAt(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY) *
                        Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 2, 1, 0.1f, 1000)), Vector3.Zero, 1000, seconds);
    }

    [Fact]
    public async Task A_probe_does_not_wait_for_what_another_sees()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var pipelines = new Pipelines(gpu);
        var probes = pipelines.Probes;
        probes.SetProbes(gpu.Queue, [Hall, Yard], []);
        for (var i = 0; i < 4; i++)
        {
            Look(probes, true, false);
            Update(gpu, pipelines);
            if (probes.Waiting == 1) break;
        }

        Assert.Equal((2, 1), (probes.ActiveCount, probes.Waiting));
        Assert.Equal(1, Look(probes, true));
        Assert.Equal([Hall.Position], _positions);
    }

    [Fact]
    public async Task A_walk_from_before_a_change_does_not_count()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var pipelines = new Pipelines(gpu);
        var probes = pipelines.Probes;
        probes.SetProbes(gpu.Queue, [Hall], []);
        Update(gpu, pipelines);
        Look(probes, false);

        probes.BeginLook(_positions);
        probes.SetProbes(gpu.Queue, [Hall], [new LevelLight("Lamp", LevelLightKind.Point, Vector3.UnitY, -Vector3.UnitY, Vector3.One, 1, 5)]);
        Update(gpu, pipelines);
        probes.EndLook(0, false);
        Update(gpu, pipelines);
        Assert.Equal(1, probes.Waiting);

        Look(probes, false);
        Look(probes, false);
        Update(gpu, pipelines);
        Assert.Equal(0, probes.Waiting);
    }

    [Fact]
    public async Task A_sun_that_moves_all_the_time_lets_every_probe_have_its_turn()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var pipelines = new Pipelines(gpu);
        var probes = pipelines.Probes;
        probes.SetProbes(gpu.Queue, [Hall, Yard], []);
        HashSet<Vector3> sharp = [];
        for (var i = 0; i < 8; i++)
        {
            _sun = _sun.After(0.01f);
            Look(probes, false, false);
            Update(gpu, pipelines);
            probes.BeginLook(_positions);
            sharp.UnionWith(new[] { Hall.Position, Yard.Position }.Except(_positions));
        }

        Assert.Equal(2, sharp.Count);
    }

    /// <summary>A whole walk.</summary>
    /// <returns>How many probes were in it.</returns>
    private int Look(ProbePipeline probes, params bool[] isWaiting)
    {
        probes.BeginLook(_positions);
        for (var i = 0; i < probes.LookedAt; i++) probes.EndLook(i, isWaiting[i]);
        return probes.LookedAt;
    }

    private void Update(TestGpu gpu, Pipelines pipelines, bool uploading = false)
    {
        pipelines.Sky.Update(gpu.Queue, _sun, new SkyLight(), null);
        pipelines.Probes.Update(gpu.Queue, pipelines.Draws, true, uploading, true, _lights, _sun, new SkyLight(), Vector3.Zero,
            pipelines.SunShadows, pipelines.Sky, pipelines.LightShadows, null);
    }

    private static LevelProbe Probe(string name, float x) =>
        new(name, new Vector3(x, 0, 0), Quaternion.Identity, new Vector3(10));

    private sealed class Pipelines : IDisposable
    {
        private readonly GBuffer _gBuffer;
        private readonly PbrPipeline _materials;
        private readonly MeshletPipeline _meshlets;

        public Pipelines(TestGpu gpu)
        {
            var shaders = new CompiledShaderManager();
            var shadowDepth = shaders.GetCurrentShader<IShadowDepthShader>();
            _gBuffer = GBuffer.Create(gpu.Loader, TextureFormat.BGRA8UnormSrgb, TextureFormat.RGB10A2Unorm, TextureFormat.RGBA8Unorm,
                TextureFormat.RGBA16Float, TextureFormat.RG32Uint, TextureFormat.RGBA16Float, TextureFormat.R8Unorm,
                TextureFormat.BGRA8Unorm, TextureFormat.Depth32Float, 16, 16);
            _materials = PbrPipeline.Create(gpu.Loader, shaders.GetCurrentShader<IPbrGBufferShader>(),
                shaders.GetCurrentShader<IPbrDeferredLightingShader>(), _gBuffer);
            _meshlets = new MeshletPipeline(gpu.Loader, MeshletShaders.From(shaders));
            SunShadows = new SunShadowPipeline(gpu.Loader, shadowDepth, _materials, _meshlets);
            LightShadows = new LightShadowPipeline(gpu.Loader, shadowDepth, _materials, _meshlets);
            Sky = new SkyPipeline(gpu.Loader, SkyShaders.From(shaders));
            Probes = new ProbePipeline(gpu.Loader, ProbeShaders.From(shaders), _materials, _meshlets);
        }

        public List<PbrInstancedMeshBuffer> Draws { get; } = [];
        public SunShadowPipeline SunShadows { get; }
        public LightShadowPipeline LightShadows { get; }
        public SkyPipeline Sky { get; }
        public ProbePipeline Probes { get; }

        public void Dispose()
        {
            Probes.Dispose();
            Sky.Dispose();
            LightShadows.Dispose();
            SunShadows.Dispose();
            _meshlets.Dispose();
            _materials.Dispose();
            _gBuffer.Dispose();
        }
    }
}
