using Client.Renderer.Resources;
using Client.WebGpu;
using Client.Wgsl;
using Interception;
using WebGpuSharp;

namespace Client.Renderer.Pipelines;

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
    private Texture? _texture;
    private TextureView? _view;
    private TextureView[] _levels = [];
    private BindGroup[] _groups = []; // One per level; the first reads the image.
    private TextureView? _image;
    private (u32 Width, u32 Height) _size;

    public ColorPyramid(ResourceManager loader, IColorDownsampleShader shader, string label)
    {
        (_loader, _shader, _label) = (loader, shader, label);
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
    public TextureView View => _view ?? throw new InvalidOperationException("The pyramid hasn't been built yet.");

    /// <summary>Records filling every level from <paramref name="image"/>.</summary>
    public void Build(CommandEncoder commands, TextureView image, u32 width, u32 height, PassTimestampWrites? timestamps)
    {
        EnsureGroups(image, width, height);
        using var pass = commands.BeginComputePass(new ComputePassDescriptor { Label = _label, TimestampWrites = timestamps });
        pass.SetPipeline(_pipeline);
        for (var level = 0; level < _groups.Length; level++)
        {
            var (across, down) = LevelSize(level);
            pass.SetBindGroup(0, _groups[level]);
            pass.DispatchWorkgroups((across + WorkgroupSize - 1) / WorkgroupSize, (down + WorkgroupSize - 1) / WorkgroupSize, 1);
        }
    }

    private (u32 Width, u32 Height) LevelSize(i32 level) =>
        (Math.Max(_size.Width >> (level + 1), 1), Math.Max(_size.Height >> (level + 1), 1));

    private void EnsureGroups(TextureView image, u32 width, u32 height)
    {
        if (_size == (width, height) && ReferenceEquals(_image, image)) return;
        var device = _loader.Gpu.Device;
        if (_size != (width, height))
        {
            Release();
            _size = (width, height);
            var (w, h) = LevelSize(0);
            var count = Math.Min(MostLevels, (i32)u32.Log2(Math.Min(w, h)) + 1);
            _texture = device.CreateTexture(new TextureDescriptor
            {
                Label = _label,
                Usage = TextureUsage.StorageBinding | TextureUsage.TextureBinding,
                Dimension = TextureDimension.D2,
                Size = new Extent3D(w, h, 1),
                Format = TextureFormat.RGBA16Float,
                MipLevelCount = (u32)count,
                SampleCount = 1,
            });
            _view = _texture.CreateView();
            _levels = new TextureView[count];
            for (var i = 0; i < count; i++)
                _levels[i] = _texture.CreateView(new TextureViewDescriptor
                {
                    Label = $"{_label} Level {i}",
                    Format = TextureFormat.RGBA16Float,
                    Dimension = TextureViewDimension.D2,
                    Aspect = TextureAspect.All,
                    BaseMipLevel = (u32)i,
                    MipLevelCount = 1,
                    BaseArrayLayer = 0,
                    ArrayLayerCount = 1,
                });
        }

        foreach (var group in _groups) _loader.Retire(group);
        _image = image;
        _groups = new BindGroup[_levels.Length];
        for (var i = 0; i < _groups.Length; i++)
            _groups[i] = _shader.CreateBindGroup0(device, _layout, i == 0 ? image : _levels[i - 1], Sampler, _levels[i]);
    }

    public bool IsUpToDate(IColorDownsampleShader shader) => _shader == shader;

    private void Release()
    {
        foreach (var group in _groups) _loader.Retire(group);
        foreach (var level in _levels) _loader.Retire(level);
        if (_view is not null) _loader.Retire(_view);
        if (_texture is not null) _loader.Retire(_texture);
        (_groups, _levels, _view, _texture, _image) = ([], [], null, null, null);
    }

    public void Dispose()
    {
        Release();
        _loader.Retire(_pipeline);
        _loader.Retire(_layout);
        _loader.Retire(Sampler);
    }
}
