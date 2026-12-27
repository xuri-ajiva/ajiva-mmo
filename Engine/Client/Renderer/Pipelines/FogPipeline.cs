using System.Numerics;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Profiling;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Interception;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Pipelines;

internal readonly record struct FogShaders(IFogScatterShader Scatter, IFogIntegrateShader Integrate)
{
    public static FogShaders From(IShaderManager shaders) =>
        new(shaders.GetCurrentShader<IFogScatterShader>(), shaders.GetCurrentShader<IFogIntegrateShader>());
}

/// <summary>
/// Calculates the fog between the camera and any point in view, once per frame in a coarse grid, so that everything in
/// the scene looks it up with a single read: <see cref="SceneMergeShader"/> for what is opaque,
/// <see cref="PbrForwardShader"/> for what is transparent.
/// </summary>
[ExcludeFromInterception] // No per-call instrumentation in the frame's inner steps.
internal sealed class FogPipeline : IDisposable
{
    private const TextureFormat Format = TextureFormat.RGBA16Float;
    private const u32 Width = 160, Height = 90, Depth = 64;
    // Camera jumps larger than this drop history so teleports and cuts don't ghost.
    private const f32 CutDistanceSquared = 100f;
    private const f32 CutMinDot = 0.5f;

    private readonly ResourceManager _loader;
    private readonly FogShaders _shaders;
    private readonly BindGroupLayout _scatterLayout, _integrateLayout;
    private readonly ComputePipeline _scatterPipeline, _integratePipeline;
    private readonly AjivaBuffer<FogUniforms> _uniforms;
    private readonly AjivaBuffer<FogScatterShader.TemporalUniforms> _temporalUniforms;
    private readonly Texture[] _cells;
    private readonly TextureView[] _cellsViews;
    private readonly Texture _fog;
    private readonly Sampler _historySampler;
    private readonly BindGroup[] _integrateGroups;
    private readonly BindGroup?[] _scatterGroups = new BindGroup?[2];
    private readonly ScatterKey?[] _scatterKeys = new ScatterKey?[2];

    private readonly record struct ScatterKey(
        Buffer Scene, u64 SceneOffset, u64 SceneSize, Buffer Lights, u64 LightsSize, Buffer Clusters,
        Buffer ShadowUniforms, u64 ShadowOffset, u64 ShadowSize, TextureView ShadowMap, Sampler ShadowSampler,
        TextureView GlassMap, Sampler GlassSampler, Buffer SkyDiffuse,
        TextureView LightShadows0, TextureView LightShadows1, TextureView LightShadows2, Sampler LightShadowSampler);

    private bool _writeSecond;

    /// <summary>After this much drift the noise in <see cref="FogScatterShader"/> is the same again.</summary>
    private const f32 PatchDriftPeriod = 256;

    private Vector3 _patchDrift;

    private bool _hasHistory;
    private u32 _frameIndex;
    private Fog? _lastSettings;
    private Vector3 _prevPosition, _prevForward;

    /// <summary>Puts the banks back to where they were before the wind carried them.</summary>
    public void ResetDrift() => _patchDrift = default;

    /// <summary>Drops temporal reprojection history so the next frame starts fresh (e.g. after switching render worlds).</summary>
    public void ResetHistory()
    {
        _hasHistory = false;
        _frameIndex = 0;
        _lastSettings = null;
    }
    private Matrix4x4 _prevViewProjection;
    private f32 _prevDistance;

    public FogPipeline(ResourceManager loader, FogShaders shaders)
    {
        (_loader, _shaders) = (loader, shaders);
        var device = loader.Gpu.Device;
        _scatterLayout = shaders.Scatter.CreateBindGroupLayout0(device, lightsBufferMinSize: 0, clusterLightsMinSize: 0);
        _integrateLayout = shaders.Integrate.CreateBindGroupLayout0(device);
        using (var layout = shaders.Scatter.CreatePipelineLayout(device, _scatterLayout))
        using (var module = shaders.Scatter.CreateShaderModule(device))
            _scatterPipeline = CreatePipeline("Fog: light", layout, module, shaders.Scatter.ComputeEntryPoint);
        using (var layout = shaders.Integrate.CreatePipelineLayout(device, _integrateLayout))
        using (var module = shaders.Integrate.CreateShaderModule(device))
            _integratePipeline = CreatePipeline("Fog: sum", layout, module, shaders.Integrate.ComputeEntryPoint);

        _uniforms = loader.CreateBuffer<FogUniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            "Fog Uniforms");
        _temporalUniforms = loader.CreateBuffer<FogScatterShader.TemporalUniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            "Fog Temporal Uniforms");
        _cells = [CreateGrid("Fog Cells A"), CreateGrid("Fog Cells B")];
        _cellsViews = [_cells[0].CreateView(), _cells[1].CreateView()];
        _fog = CreateGrid("Fog");
        View = _fog.CreateView();
        _historySampler = device.CreateSampler(new SamplerDescriptor
        {
            Label = "Fog History Sampler",
            AddressModeU = AddressMode.ClampToEdge,
            AddressModeV = AddressMode.ClampToEdge,
            AddressModeW = AddressMode.ClampToEdge,
            MagFilter = FilterMode.Linear,
            MinFilter = FilterMode.Linear,
            MipmapFilter = MipmapFilterMode.Nearest,
        }) ?? throw new InvalidOperationException("Dawn could not create the fog history sampler.");
        _integrateGroups =
        [
            shaders.Integrate.CreateBindGroup0(device, _integrateLayout, _uniforms.Buffer, _cellsViews[0], View,
                ubOffset: _uniforms.OffsetBytes, ubSize: _uniforms.Size),
            shaders.Integrate.CreateBindGroup0(device, _integrateLayout, _uniforms.Buffer, _cellsViews[1], View,
                ubOffset: _uniforms.OffsetBytes, ubSize: _uniforms.Size),
        ];

        Texture CreateGrid(string label) => device.CreateTexture(new TextureDescriptor
        {
            Label = label,
            Usage = TextureUsage.StorageBinding | TextureUsage.TextureBinding,
            Dimension = TextureDimension.D3,
            Size = new Extent3D(Width, Height, Depth),
            Format = Format,
            MipLevelCount = 1,
            SampleCount = 1,
        });

        ComputePipeline CreatePipeline(string label, PipelineLayout layout, ShaderModule module, string entryPoint) =>
            device.CreateComputePipelineSync(new ComputePipelineDescriptor
            {
                Label = label, Layout = layout, Compute = new ComputeState { Module = module, EntryPoint = entryPoint },
            });
    }

    /// <summary>The light of the fog up to a point in rgb, and how much gets through from there in alpha.</summary>
    public TextureView View { get; }

    /// <summary>One <see cref="FogUniforms"/>; its distance is 0 while there is no fog.</summary>
    public AjivaBuffer<FogUniforms> Uniforms => _uniforms;

    /// <summary>How far the grid reaches; 0 without fog.</summary>
    public static f32 DistanceOf(Fog settings) =>
        settings is { Enabled: true, Density: > 0 } ? Math.Max(settings.Distance, 1) : 0;

    /// <summary>Records the fog of this frame. Shadow maps must be drawn and the lights sorted into clusters.</summary>
    /// <param name="sunColor">The sun's light at the ground, for the fog past the grid.</param>
    /// <param name="deltaTime">In seconds, for the wind.</param>
    public void Draw(CommandEncoder commands, Queue queue, Fog settings, in CameraView camera, Vector3 toSun,
        Vector3 sunColor, Vector3 ambient, ForwardPlusPipeline lighting, SunShadowPipeline shadows, SkyPipeline sky,
        LightShadowPipeline lightShadows, f32 deltaTime, GpuTimer? timer)
    {
        var distance = DistanceOf(settings);
        var (forward, right, up) = camera.Rays;
        var patchFrequency = 1 / Math.Max(settings.PatchSize, 0.1f);
        _patchDrift += settings.Wind * (deltaTime * patchFrequency);
        _patchDrift = new Vector3(Wrap(_patchDrift.X), Wrap(_patchDrift.Y), Wrap(_patchDrift.Z));
        var uniforms = new FogUniforms
        {
            CameraPositionRef = camera.Position,
            Density = settings.Density,
            ForwardRef = forward,
            Distance = distance,
            RightRef = right,
            Height = settings.Height,
            UpRef = up,
            InverseFalloff = 1 / Math.Max(settings.Falloff, 0.01f),
            ColorRef = settings.Color ?? Vector3.One,
            Anisotropy = Math.Clamp(settings.Anisotropy, -0.9f, 0.9f),
            ToSunRef = toSun,
            SunStrength = settings.SunStrength,
            SunColorRef = sunColor,
            LampStrength = settings.LampStrength,
            AmbientRef = ambient,
            SkyStrength = settings.SkyStrength,
            StartDistance = Math.Max(settings.StartDistance, 0f),
            FadeDistance = Math.Max(settings.FadeDistance, 0f),
            BeamSaturation = Math.Max(settings.BeamSaturation, 0f),
            Patchiness = Math.Clamp(settings.Patchiness, 0f, 1f),
            PatchDriftRef = _patchDrift,
            PatchFrequency = patchFrequency,
        };
        queue.WriteBuffer(_uniforms.Buffer, _uniforms.OffsetBytes,
            new ReadOnlySpan<FogUniforms>(ref uniforms));
        if (distance == 0)
        {
            _hasHistory = false;
            return;
        }

        var blend = Math.Clamp(settings.TemporalBlend, 0f, 0.95f);
        var cut = !_hasHistory || settings != _lastSettings ||
                  Vector3.DistanceSquared(camera.Position, _prevPosition) > CutDistanceSquared ||
                  Vector3.Dot(forward, _prevForward) < CutMinDot;
        var historyWeight = cut ? 0f : blend;
        var jitter = historyWeight > 0f ? JitterFor(++_frameIndex) : new Vector3(0.5f);
        var temporal = new FogScatterShader.TemporalUniforms
        {
            PrevViewProjectionRef = cut ? camera.ViewProjectionMatrix : _prevViewProjection,
            JitterRef = jitter,
            HistoryWeight = historyWeight,
            PrevDistance = cut ? 0f : _prevDistance,
        };
        queue.WriteBuffer(_temporalUniforms.Buffer, _temporalUniforms.OffsetBytes,
            new ReadOnlySpan<FogScatterShader.TemporalUniforms>(ref temporal));

        _hasHistory = true;
        _lastSettings = settings;
        _prevPosition = camera.Position;
        _prevForward = forward;
        _prevViewProjection = camera.ViewProjectionMatrix;
        _prevDistance = distance;

        var current = _writeSecond ? 1 : 0;
        var previous = 1 - current;
        _writeSecond = !_writeSecond;

        var (lights, lightsSize) = lighting.Lights;
        var (scene, receivers) = (lighting.SceneUniforms, shadows.ReceiverUniforms);
        var shadowMap = shadows.MapView;
        var glassMap = shadows.GlassMapView;
        var lightMap0 = lightShadows.MapView(0);
        var lightMap1 = lightShadows.MapView(1);
        var lightMap2 = lightShadows.MapView(2);
        var scatterKey = new ScatterKey(scene.Buffer, scene.OffsetBytes, scene.Size, lights, lightsSize,
            lighting.ClusterLights, receivers.Buffer, receivers.OffsetBytes, receivers.Size, shadowMap,
            shadows.ShadowSampler, glassMap, shadows.GlassSampler, sky.Diffuse,
            lightMap0, lightMap1, lightMap2, lightShadows.Sampler);
        if (_scatterGroups[current] is null || _scatterKeys[current] != scatterKey)
        {
            if (_scatterGroups[current] is { } oldGroup) _loader.Retire(oldGroup);
            _scatterGroups[current] = _shaders.Scatter.CreateBindGroup0(_loader.Gpu.Device, _scatterLayout,
                _uniforms.Buffer, scene.Buffer, lights, lighting.ClusterLights, receivers.Buffer, shadowMap,
                shadows.ShadowSampler, glassMap, shadows.GlassSampler, sky.Diffuse, lightMap0, lightMap1, lightMap2,
                lightShadows.Sampler, _cellsViews[current], _temporalUniforms.Buffer, _cellsViews[previous],
                _historySampler,
                ubOffset: _uniforms.OffsetBytes, ubSize: _uniforms.Size,
                ubSceneOffset: scene.OffsetBytes, ubSceneSize: scene.Size, lightsBufferSize: lightsSize,
                ubShadowOffset: receivers.OffsetBytes, ubShadowSize: receivers.Size,
                ubTemporalOffset: _temporalUniforms.OffsetBytes, ubTemporalSize: _temporalUniforms.Size);
            _scatterKeys[current] = scatterKey;
        }

        using var pass = commands.BeginComputePass(new ComputePassDescriptor
            { Label = "Fog", TimestampWrites = timer?.Pass(RenderPassNames.Fog) });
        pass.SetPipeline(_scatterPipeline);
        pass.SetBindGroup(0, _scatterGroups[current]!);
        pass.DispatchWorkgroups((Width + 3) / 4, (Height + 3) / 4, (Depth + 3) / 4);
        pass.SetPipeline(_integratePipeline);
        pass.SetBindGroup(0, _integrateGroups[current]);
        pass.DispatchWorkgroups((Width + 7) / 8, (Height + 7) / 8, 1);
    }

    private static f32 Wrap(f32 drift) => drift - MathF.Floor(drift / PatchDriftPeriod) * PatchDriftPeriod;

    /// <summary>Roberts' R3 low-discrepancy sequence in [0, 1)^3 so consecutive frames sample evenly across each cell.</summary>
    private static Vector3 JitterFor(u32 frame)
    {
        const f32 g = 1.2207440846f; // Real root of x^3 = x + 1.
        const f32 a1 = 1f / g;
        const f32 a2 = 1f / (g * g);
        const f32 a3 = 1f / (g * g * g);
        return new Vector3(Frac(0.5f + a1 * frame), Frac(0.5f + a2 * frame), Frac(0.5f + a3 * frame));

        static f32 Frac(f32 x) => x - MathF.Floor(x);
    }

    public bool IsUpToDate(FogShaders shaders) => _shaders == shaders;

    public void Dispose()
    {
        for (var i = 0; i < _scatterGroups.Length; i++)
        {
            if (_scatterGroups[i] is { } group) _loader.Retire(group);
            _scatterGroups[i] = null;
            _scatterKeys[i] = null;
        }
        foreach (var group in _integrateGroups) _loader.Retire(group);
        _loader.Retire(_historySampler);
        _loader.Retire(_scatterPipeline);
        _loader.Retire(_integratePipeline);
        _loader.Retire(_scatterLayout);
        _loader.Retire(_integrateLayout);
        foreach (var view in _cellsViews) _loader.Retire(view);
        _loader.Retire(View);
        foreach (var tex in _cells) _loader.Retire(tex);
        _loader.Retire(_fog);
        _temporalUniforms.Dispose();
        _uniforms.Dispose();
    }
}
