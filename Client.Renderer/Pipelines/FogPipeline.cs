using System.Numerics;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Profiling;
using Client.Renderer.Resources;
using Client.WebGpu;
using Client.Wgsl;
using Interception;
using WebGpuSharp;

namespace Client.Renderer.Pipelines;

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

    private readonly ResourceManager _loader;
    private readonly FogShaders _shaders;
    private readonly BindGroupLayout _scatterLayout, _integrateLayout;
    private readonly ComputePipeline _scatterPipeline, _integratePipeline;
    private readonly AjivaBuffer<FogScatterShader.FogUniforms> _uniforms;
    private readonly Texture _cells, _fog;
    private readonly TextureView _cellsView;
    private readonly BindGroup _integrateGroup;
    private BindGroup? _scatterGroup;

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

        _uniforms = loader.CreateBuffer<FogScatterShader.FogUniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            "Fog Uniforms");
        _cells = CreateGrid("Fog Cells");
        _fog = CreateGrid("Fog");
        _cellsView = _cells.CreateView();
        View = _fog.CreateView();
        _integrateGroup = shaders.Integrate.CreateBindGroup0(device, _integrateLayout, _uniforms.Buffer, _cellsView, View,
            ubOffset: _uniforms.OffsetBytes, ubSize: _uniforms.Size);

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

    /// <summary>One <see cref="FogScatterShader.FogUniforms"/>; its distance is 0 while there is no fog.</summary>
    public AjivaBuffer<FogScatterShader.FogUniforms> Uniforms => _uniforms;

    /// <summary>How far the grid reaches; 0 without fog.</summary>
    public static f32 DistanceOf(Fog settings) =>
        settings is { Enabled: true, Density: > 0 } ? Math.Max(settings.Distance, 1) : 0;

    /// <summary>Records the fog of this frame. Shadow maps must be drawn and the lights sorted into clusters.</summary>
    /// <param name="sunColor">The sun's light at the ground, for the fog past the grid.</param>
    public void Draw(CommandEncoder commands, Queue queue, Fog settings, in CameraView camera, Vector3 toSun,
        Vector3 sunColor, Vector3 ambient, ForwardPlusPipeline lighting, SunShadowPipeline shadows, SkyPipeline sky,
        LightShadowPipeline lightShadows, GpuTimer? timer)
    {
        var distance = DistanceOf(settings);
        var (forward, right, up) = camera.Rays;
        var uniforms = new FogScatterShader.FogUniforms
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
        };
        queue.WriteBuffer(_uniforms.Buffer, _uniforms.OffsetBytes,
            new ReadOnlySpan<FogScatterShader.FogUniforms>(ref uniforms));
        if (distance == 0) return;

        if (_scatterGroup is not null) _loader.Retire(_scatterGroup);
        var (lights, lightsSize) = lighting.Lights;
        var (scene, receivers) = (lighting.SceneUniforms, shadows.ReceiverUniforms);
        _scatterGroup = _shaders.Scatter.CreateBindGroup0(_loader.Gpu.Device, _scatterLayout, _uniforms.Buffer, scene.Buffer,
            lights, lighting.ClusterLights, receivers.Buffer, shadows.MapView, shadows.ShadowSampler, shadows.GlassMapView,
            shadows.GlassSampler, sky.Diffuse, lightShadows.MapView(0), lightShadows.MapView(1), lightShadows.MapView(2),
            lightShadows.Sampler, _cellsView, ubOffset: _uniforms.OffsetBytes, ubSize: _uniforms.Size,
            ubSceneOffset: scene.OffsetBytes, ubSceneSize: scene.Size, lightsBufferSize: lightsSize,
            ubShadowOffset: receivers.OffsetBytes, ubShadowSize: receivers.Size);

        using var pass = commands.BeginComputePass(new ComputePassDescriptor
            { Label = "Fog", TimestampWrites = timer?.Pass(RenderPassNames.Fog) });
        pass.SetPipeline(_scatterPipeline);
        pass.SetBindGroup(0, _scatterGroup);
        pass.DispatchWorkgroups((Width + 3) / 4, (Height + 3) / 4, (Depth + 3) / 4);
        pass.SetPipeline(_integratePipeline);
        pass.SetBindGroup(0, _integrateGroup);
        pass.DispatchWorkgroups((Width + 7) / 8, (Height + 7) / 8, 1);
    }

    public bool IsUpToDate(FogShaders shaders) => _shaders == shaders;

    public void Dispose()
    {
        if (_scatterGroup is not null) _loader.Retire(_scatterGroup);
        _loader.Retire(_integrateGroup);
        _loader.Retire(_scatterPipeline);
        _loader.Retire(_integratePipeline);
        _loader.Retire(_scatterLayout);
        _loader.Retire(_integrateLayout);
        _loader.Retire(_cellsView);
        _loader.Retire(View);
        _loader.Retire(_cells);
        _loader.Retire(_fog);
        _uniforms.Dispose();
    }
}
