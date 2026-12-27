using System.Numerics;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.Wgsl;
using Engine.Interception;
using WebGpuSharp;

namespace Engine.Client.Renderer.Pipelines;

/// <summary>
/// A depth buffer's farthest depths at every power of two, for asking whether something is hidden with a few texel
/// reads, and the camera it was seen with. Empty until the first <see cref="Build"/> and after a change of size.
/// </summary>
[ExcludeFromInterception]
internal sealed class DepthPyramid : IDisposable
{
    private readonly ResourceManager _loader;
    private readonly IDepthPyramidCopyShader _copyShader;
    private readonly IDepthPyramidCopyMultisampledShader _copyMultisampledShader;
    private readonly IDepthPyramidReduceShader _reduceShader;
    private readonly BindGroupLayout _copyLayout, _copyMultisampledLayout, _reduceLayout;
    private readonly ComputePipeline _copyPipeline, _copyMultisampledPipeline, _reducePipeline;

    private Texture? _texture;
    private TextureView[] _levels = [];
    private BindGroup[] _reduceGroups = [];
    private (TextureView Depth, bool Multisampled, BindGroup Group)? _copyGroup;
    private (u32 Width, u32 Height) _screen;

    public DepthPyramid(ResourceManager loader, IDepthPyramidCopyShader copyShader,
        IDepthPyramidCopyMultisampledShader copyMultisampledShader, IDepthPyramidReduceShader reduceShader)
    {
        _loader = loader;
        _copyShader = copyShader;
        _copyMultisampledShader = copyMultisampledShader;
        _reduceShader = reduceShader;
        var device = loader.Gpu.Device;
        _copyLayout = copyShader.CreateBindGroupLayout0(device);
        _copyMultisampledLayout = copyMultisampledShader.CreateBindGroupLayout0(device);
        _reduceLayout = reduceShader.CreateBindGroupLayout0(device);
        using var copyPipelineLayout = copyShader.CreatePipelineLayout(device, _copyLayout);
        using var reducePipelineLayout = reduceShader.CreatePipelineLayout(device, _reduceLayout);
        using var copyMultisampledPipelineLayout =
            copyMultisampledShader.CreatePipelineLayout(device, _copyMultisampledLayout);
        using var copyMultisampledModule = copyMultisampledShader.CreateShaderModule(device);
        using var copyModule = copyShader.CreateShaderModule(device);
        using var reduceModule = reduceShader.CreateShaderModule(device);
        _copyPipeline = Create("Depth pyramid: finest level", copyPipelineLayout, copyModule, copyShader.ComputeEntryPoint);
        _copyMultisampledPipeline = Create("Depth pyramid: finest level of samples", copyMultisampledPipelineLayout,
            copyMultisampledModule, copyMultisampledShader.ComputeEntryPoint);
        _reducePipeline = Create("Depth pyramid: next level", reducePipelineLayout, reduceModule, reduceShader.ComputeEntryPoint);
        EnsureSize(1, 1);

        ComputePipeline Create(string label, PipelineLayout layout, ShaderModule module, string entryPoint) =>
            device.CreateComputePipelineSync(new ComputePipelineDescriptor
            {
                Label = label,
                Layout = layout,
                Compute = new ComputeState { Module = module, EntryPoint = entryPoint },
            });
    }

    /// <summary>All levels, always bindable.</summary>
    public TextureView View { get; private set; } = null!;

    /// <summary>How to test against the pyramid's contents; default, which hides nothing, while it has none.</summary>
    public Occluders Occluders { get; private set; }

    /// <summary>Makes the pyramid fit a depth buffer. Another size than before empties it.</summary>
    public void EnsureSize(u32 width, u32 height)
    {
        if (_texture is not null && _screen == (width, height)) return;
        ReleaseTexture();
        _screen = (width, height);
        Occluders = default;

        var (levelWidth, levelHeight) = (PowerOfTwoIn(width), PowerOfTwoIn(height));
        var levels = (u32)BitOperations.Log2(Math.Max(levelWidth, levelHeight)) + 1;
        _texture = _loader.Gpu.Device.CreateTexture(new TextureDescriptor
        {
            Label = "Depth Pyramid",
            Usage = TextureUsage.TextureBinding | TextureUsage.StorageBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(levelWidth, levelHeight, 1),
            Format = TextureFormat.R32Float,
            MipLevelCount = levels,
            SampleCount = 1,
        });
        View = CreateView(0, levels);
        _levels = new TextureView[levels];
        for (var level = 0u; level < levels; level++) _levels[level] = CreateView(level, 1);
        _reduceGroups = new BindGroup[levels - 1];
        for (var i = 0; i < _reduceGroups.Length; i++)
            _reduceGroups[i] = _reduceShader.CreateBindGroup0(_loader.Gpu.Device, _reduceLayout, _levels[i], _levels[i + 1]);

        static u32 PowerOfTwoIn(u32 size) => 1u << BitOperations.Log2(size);

        TextureView CreateView(u32 firstLevel, u32 count) => _texture.CreateView(new TextureViewDescriptor
        {
            Label = $"Depth Pyramid - {firstLevel}",
            Format = TextureFormat.R32Float,
            Dimension = TextureViewDimension.D2,
            Aspect = TextureAspect.All,
            BaseMipLevel = firstLevel,
            MipLevelCount = count,
            BaseArrayLayer = 0,
            ArrayLayerCount = 1,
        });
    }

    /// <summary>Records filling the pyramid from a depth buffer of the size given to <see cref="EnsureSize"/>.</summary>
    /// <param name="multisampled">Whether <paramref name="depth"/> has <see cref="VisibilityPipeline.SampleCount"/>
    /// samples instead of one.</param>
    /// <param name="projection">The perspective projection the depth was drawn with, System.Numerics order.</param>
    public void Build(CommandEncoder commands, TextureView depth, bool multisampled, Matrix4x4 view,
        Matrix4x4 projection, PassTimestampWrites? timestamps)
    {
        if (_copyGroup is not { } copy || !ReferenceEquals(copy.Depth, depth))
        {
            if (_copyGroup is { } stale) _loader.Retire(stale.Group);
            var device = _loader.Gpu.Device;
            _copyGroup = copy = (depth, multisampled, multisampled
                ? _copyMultisampledShader.CreateBindGroup0(device, _copyMultisampledLayout, depth, _levels[0])
                : _copyShader.CreateBindGroup0(device, _copyLayout, depth, _levels[0]));
        }

        using var pass = commands.BeginComputePass(new ComputePassDescriptor
            { Label = "Depth pyramid", TimestampWrites = timestamps });
        var (width, height) = (_texture!.GetWidth(), _texture.GetHeight());
        pass.SetPipeline(copy.Multisampled ? _copyMultisampledPipeline : _copyPipeline);
        pass.SetBindGroup(0, copy.Group);
        pass.DispatchWorkgroups((width + 7) / 8, (height + 7) / 8, 1);
        pass.SetPipeline(_reducePipeline);
        for (var i = 0; i < _reduceGroups.Length; i++)
        {
            pass.SetBindGroup(0, _reduceGroups[i]);
            pass.DispatchWorkgroups((Math.Max(width >> (i + 1), 1) + 7) / 8, (Math.Max(height >> (i + 1), 1) + 7) / 8, 1);
        }

        Occluders = new Occluders
        {
            ViewRef = view,
            ProjectionScale = new(projection.M11, projection.M22),
            DepthOffset = -projection.M33,
            DepthFactor = projection.M43,
            PyramidSize = new(width, height),
            PixelSize = new(1f / _screen.Width, 1f / _screen.Height),
        };
    }

    private void ReleaseTexture()
    {
        if (_copyGroup is { } copy) _loader.Retire(copy.Group);
        _copyGroup = null;
        foreach (var group in _reduceGroups) _loader.Retire(group);
        foreach (var level in _levels) _loader.Retire(level);
        if (_texture is null) return;
        _loader.Retire(View);
        _loader.Retire(_texture);
        _texture = null;
    }

    public void Dispose()
    {
        ReleaseTexture();
        _loader.Retire(_copyPipeline);
        _loader.Retire(_copyMultisampledPipeline);
        _loader.Retire(_reducePipeline);
        _loader.Retire(_copyLayout);
        _loader.Retire(_copyMultisampledLayout);
        _loader.Retire(_reduceLayout);
    }
}
