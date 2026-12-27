using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Interception;
using WebGpuSharp;

namespace Engine.Client.Renderer.Pipelines;

/// <summary>
/// Ever smaller copies of an image, each texel the average of four of the next finer one, so a single read tells how much
/// light an area holds. Level 0 has half the image's size.
/// </summary>
[ExcludeFromInterception] // No per-call instrumentation in the frame's inner steps.
internal sealed class ColorPyramid : IDisposable
{
    private const i32 MostLevels = 6;
    private const u32 WorkgroupSize = 8;

    private readonly ResourceManager _loader;
    private readonly IColorDownsampleShader _shader;
    private readonly string _label;
    private readonly BindGroupLayout _layout;
    private readonly ComputePipeline _pipeline;
    private readonly LevelTexture _levels;
    private BindGroup[] _groups = []; // One per level; the first reads the image.
    private TextureView? _image;

    public ColorPyramid(ResourceManager loader, IColorDownsampleShader shader, string label)
    {
        (_loader, _shader, _label) = (loader, shader, label);
        _levels = new LevelTexture(loader, label, TextureUsage.StorageBinding, MostLevels);
        var device = loader.Gpu.Device;
        _layout = shader.CreateBindGroupLayout0(device);
        using var pipelineLayout = shader.CreatePipelineLayout(device, _layout);
        using var module = shader.CreateShaderModule(device);
        _pipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
        {
            Label = label,
            Layout = pipelineLayout,
            Compute = new ComputeState { Module = module, EntryPoint = shader.ComputeEntryPoint },
        });
        Sampler = device.CreateSampler(new SamplerDescriptor
        {
            Label = $"{label} Sampler",
            MagFilter = FilterMode.Linear,
            MinFilter = FilterMode.Linear,
            MipmapFilter = MipmapFilterMode.Linear,
        }) ?? throw new InvalidOperationException("Dawn could not create the color pyramid's sampler.");
    }

    /// <summary>Filters within and between levels, and repeats the border.</summary>
    public Sampler Sampler { get; }

    /// <summary>All levels of the last <see cref="Build"/>.</summary>
    public TextureView View => _levels.View;

    /// <summary>Makes <see cref="View"/> valid before the first <see cref="Build"/> for an image of this size.</summary>
    public void EnsureSize(u32 width, u32 height)
    {
        if (_levels.EnsureSize(width, height)) _image = null;
    }

    /// <summary>Records filling every level from <paramref name="image"/>.</summary>
    public void Build(CommandEncoder commands, TextureView image, u32 width, u32 height, PassTimestampWrites? timestamps)
    {
        EnsureGroups(image, width, height);
        using var pass = commands.BeginComputePass(new ComputePassDescriptor { Label = _label, TimestampWrites = timestamps });
        pass.SetPipeline(_pipeline);
        for (var level = 0; level < _groups.Length; level++)
        {
            var (across, down) = _levels.SizeOf(level);
            pass.SetBindGroup(0, _groups[level]);
            pass.DispatchWorkgroups((across + WorkgroupSize - 1) / WorkgroupSize, (down + WorkgroupSize - 1) / WorkgroupSize, 1);
        }
    }

    private void EnsureGroups(TextureView image, u32 width, u32 height)
    {
        if (!_levels.EnsureSize(width, height) && ReferenceEquals(_image, image)) return;
        foreach (var group in _groups) _loader.Retire(group);
        _image = image;
        var levels = _levels.Levels;
        _groups = new BindGroup[levels.Length];
        for (var i = 0; i < _groups.Length; i++)
            _groups[i] = _shader.CreateBindGroup0(_loader.Gpu.Device, _layout, i == 0 ? image : levels[i - 1], Sampler,
                levels[i]);
    }

    public bool IsUpToDate(IColorDownsampleShader shader) => _shader == shader;

    public void Dispose()
    {
        foreach (var group in _groups) _loader.Retire(group);
        _levels.Dispose();
        _loader.Retire(_pipeline);
        _loader.Retire(_layout);
        _loader.Retire(Sampler);
    }
}
