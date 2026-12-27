using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.Profiling;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Pipelines;

internal readonly record struct SkyShaders(ISkyShader Sky, ICubeDownsampleShader Downsample,
    ISkyReflectionShader Reflection, ISkyIrradianceShader Irradiance)
{
    public static SkyShaders From(IShaderManager shaders) => new(shaders.GetCurrentShader<ISkyShader>(),
        shaders.GetCurrentShader<ICubeDownsampleShader>(), shaders.GetCurrentShader<ISkyReflectionShader>(),
        shaders.GetCurrentShader<ISkyIrradianceShader>());
}

/// <summary>
/// The sky as three things shaders read: a cube map of it (<see cref="SkyShader"/>), the same blurred for reflections
/// (<see cref="SkyReflectionShader"/>), and its light on matt surfaces (<see cref="SkyIrradianceShader"/>). They change
/// only with the sun and the settings.
/// </summary>
internal sealed class SkyPipeline : IDisposable
{
    private const u32 SkySize = 512, SkyLevels = 6; // skySize in SkyReflectionShader
    private const u32 ReflectionSize = 128, ReflectionLevels = 6; // sharpestSize and lastLevel there and in the lit shaders
    private const u32 WorkgroupSize = 8;
    private const TextureFormat Format = TextureFormat.RGBA16Float;

    private readonly ResourceManager _loader;
    private readonly SkyShaders _shaders;
    private readonly BindGroupLayout _skyLayout, _downsampleLayout, _reflectionLayout, _irradianceLayout;
    private readonly ComputePipeline _skyPipeline, _downsamplePipeline, _reflectionPipeline, _irradiancePipeline;
    private readonly Texture _sky, _reflection;
    private readonly TextureView[] _skyLevels, _reflectionLevels;
    private readonly AjivaBuffer<SkyShader.SkyUniforms> _uniforms;
    private readonly BindGroup _skyGroup, _irradianceGroup;
    private readonly BindGroup[] _downsampleGroups, _reflectionGroups;
    private (Vector3 ToSun, Vector3 Sunlight, f32 Overcast)? _current;

    public SkyPipeline(ResourceManager loader, SkyShaders shaders)
    {
        _loader = loader;
        _shaders = shaders;
        var device = loader.Gpu.Device;
        (_skyLayout, _skyPipeline) = CreatePipeline("Sky", shaders.Sky.CreateBindGroupLayout0(device),
            shaders.Sky.CreatePipelineLayout, shaders.Sky.CreateShaderModule(device), shaders.Sky.ComputeEntryPoint);
        (_downsampleLayout, _downsamplePipeline) = CreatePipeline("Sky: next level",
            shaders.Downsample.CreateBindGroupLayout0(device), shaders.Downsample.CreatePipelineLayout,
            shaders.Downsample.CreateShaderModule(device), shaders.Downsample.ComputeEntryPoint);
        (_reflectionLayout, _reflectionPipeline) = CreatePipeline("Sky: reflections",
            shaders.Reflection.CreateBindGroupLayout0(device), shaders.Reflection.CreatePipelineLayout,
            shaders.Reflection.CreateShaderModule(device), shaders.Reflection.ComputeEntryPoint);
        (_irradianceLayout, _irradiancePipeline) = CreatePipeline("Sky: matt surfaces",
            shaders.Irradiance.CreateBindGroupLayout0(device, coefficientsMinSize: 0),
            shaders.Irradiance.CreatePipelineLayout, shaders.Irradiance.CreateShaderModule(device),
            shaders.Irradiance.ComputeEntryPoint);

        _sky = CreateCube("Sky", SkySize, SkyLevels);
        _reflection = CreateCube("Sky Reflections", ReflectionSize, ReflectionLevels);
        _skyLevels = LevelsOf(_sky, SkyLevels);
        _reflectionLevels = LevelsOf(_reflection, ReflectionLevels);
        View = CreateView(_sky, TextureViewDimension.Cube, 0, SkyLevels);
        ReflectionView = CreateView(_reflection, TextureViewDimension.Cube, 0, ReflectionLevels);
        Sampler = device.CreateSampler(new SamplerDescriptor
        {
            Label = "Sky",
            MagFilter = FilterMode.Linear,
            MinFilter = FilterMode.Linear,
            MipmapFilter = MipmapFilterMode.Linear,
        }) ?? throw new InvalidOperationException("Dawn could not create the sky sampler.");
        Diffuse = device.CreateBuffer(new BufferDescriptor
        {
            Label = "Sky Light On Matt Surfaces",
            Usage = BufferUsage.Storage | BufferUsage.Uniform,
            Size = (u64)Marshal.SizeOf<SkyDiffuseUniforms>(),
        });
        _uniforms = loader.CreateBuffer<SkyShader.SkyUniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            "Sky Uniforms");

        _skyGroup = shaders.Sky.CreateBindGroup0(device, _skyLayout, _uniforms.Buffer, _skyLevels[0],
            ubOffset: _uniforms.OffsetBytes, ubSize: _uniforms.Size);
        _downsampleGroups = new BindGroup[SkyLevels - 1];
        for (var i = 0; i < _downsampleGroups.Length; i++)
            _downsampleGroups[i] =
                shaders.Downsample.CreateBindGroup0(device, _downsampleLayout, _skyLevels[i], _skyLevels[i + 1]);
        _reflectionGroups = new BindGroup[ReflectionLevels];
        for (var i = 0; i < _reflectionGroups.Length; i++)
            _reflectionGroups[i] =
                shaders.Reflection.CreateBindGroup0(device, _reflectionLayout, View, Sampler, _reflectionLevels[i]);
        _irradianceGroup = shaders.Irradiance.CreateBindGroup0(device, _irradianceLayout, _skyLevels[^1], Diffuse);

        (BindGroupLayout, ComputePipeline) CreatePipeline(string label, BindGroupLayout layout,
            Func<Device, BindGroupLayout, string, PipelineLayout> createLayout, ShaderModule module, string entryPoint)
        {
            using var pipelineLayout = createLayout(device, layout, label);
            using (module)
            {
                return (layout, device.CreateComputePipelineSync(new ComputePipelineDescriptor
                {
                    Label = label,
                    Layout = pipelineLayout,
                    Compute = new ComputeState { Module = module, EntryPoint = entryPoint },
                }));
            }
        }

        Texture CreateCube(string label, u32 size, u32 levels) => device.CreateTexture(new TextureDescriptor
        {
            Label = label,
            Usage = TextureUsage.TextureBinding | TextureUsage.StorageBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(size, size, 6),
            Format = Format,
            MipLevelCount = levels,
            SampleCount = 1,
        });

        static TextureView CreateView(Texture texture, TextureViewDimension dimension, u32 level, u32 count) =>
            texture.CreateView(new TextureViewDescriptor
            {
                Format = Format,
                Dimension = dimension,
                Aspect = TextureAspect.All,
                BaseMipLevel = level,
                MipLevelCount = count,
                BaseArrayLayer = 0,
                ArrayLayerCount = 6,
            });

        static TextureView[] LevelsOf(Texture texture, u32 count)
        {
            var levels = new TextureView[count];
            for (var i = 0u; i < count; i++) levels[i] = CreateView(texture, TextureViewDimension.D2Array, i, 1);
            return levels;
        }
    }

    /// <summary>The sky without the sun, sharp.</summary>
    public TextureView View { get; }

    /// <summary>What surfaces reflect of it: from level 0 for a mirror to the last one for roughness 1.</summary>
    public TextureView ReflectionView { get; }

    /// <summary>For both cube maps.</summary>
    public Sampler Sampler { get; }

    /// <summary>One <see cref="SkyDiffuseUniforms"/>.</summary>
    public Buffer Diffuse { get; }

    /// <summary>Calculates the sky again if the sun or the settings changed. Must run before anything that reads it.</summary>
    public void Update(Queue queue, Sun sun, SkyLight settings, GpuTimer? timer)
    {
        var sunlight = settings.Enabled ? Sun.ColorAboveAir * Math.Max(settings.Brightness, 0f) : Vector3.Zero;
        var wanted = (sun.ToSun, sunlight, Math.Clamp(settings.Overcast, 0f, 1f));
        if (_current == wanted) return;
        _current = wanted;

        var uniforms = new SkyShader.SkyUniforms { ToSunRef = wanted.ToSun, SunlightRef = sunlight, Overcast = wanted.Item3 };
        queue.WriteBuffer(_uniforms.Buffer, _uniforms.OffsetBytes,
            new ReadOnlySpan<SkyShader.SkyUniforms>(ref uniforms));

        using var commands = _loader.Gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor { Label = "Sky" });
        using (var pass = commands.BeginComputePass(new ComputePassDescriptor
                   { Label = "Sky", TimestampWrites = timer?.Pass(RenderPassNames.Sky) }))
        {
            pass.SetPipeline(_skyPipeline);
            pass.SetBindGroup(0, _skyGroup);
            DispatchCube(pass, SkySize);
            pass.SetPipeline(_downsamplePipeline);
            for (var i = 0; i < _downsampleGroups.Length; i++)
            {
                pass.SetBindGroup(0, _downsampleGroups[i]);
                DispatchCube(pass, SkySize >> (i + 1));
            }

            pass.SetPipeline(_reflectionPipeline);
            for (var i = 0; i < _reflectionGroups.Length; i++)
            {
                pass.SetBindGroup(0, _reflectionGroups[i]);
                DispatchCube(pass, ReflectionSize >> i);
            }

            pass.SetPipeline(_irradiancePipeline);
            pass.SetBindGroup(0, _irradianceGroup);
            pass.DispatchWorkgroups(1, 1, 1);
        }

        commands.FinishAndSubmit(queue);

        static void DispatchCube(ComputePassEncoder pass, u32 size)
        {
            var groups = (size + WorkgroupSize - 1) / WorkgroupSize;
            pass.DispatchWorkgroups(groups, groups, 6);
        }
    }

    public bool IsUpToDate(SkyShaders shaders) => _shaders == shaders;

    public void Dispose()
    {
        foreach (var group in (ReadOnlySpan<BindGroup>)[_skyGroup, _irradianceGroup, .. _downsampleGroups,
                     .. _reflectionGroups]) _loader.Retire(group);
        foreach (var view in (ReadOnlySpan<TextureView>)[View, ReflectionView, .. _skyLevels, .. _reflectionLevels])
            _loader.Retire(view);
        foreach (var pipeline in (ReadOnlySpan<ComputePipeline>)[_skyPipeline, _downsamplePipeline, _reflectionPipeline,
                     _irradiancePipeline]) _loader.Retire(pipeline);
        foreach (var layout in (ReadOnlySpan<BindGroupLayout>)[_skyLayout, _downsampleLayout, _reflectionLayout,
                     _irradianceLayout]) _loader.Retire(layout);
        _loader.Retire(_sky);
        _loader.Retire(_reflection);
        _loader.Retire(Sampler);
        _loader.Retire(Diffuse);
        _uniforms.Dispose();
    }
}
