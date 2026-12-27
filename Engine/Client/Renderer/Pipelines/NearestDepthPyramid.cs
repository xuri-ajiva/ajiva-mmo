using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Interception;
using WebGpuSharp;

namespace Engine.Client.Renderer.Pipelines;

/// <summary>
/// Ever smaller copies of a depth buffer, each texel the nearest of those it covers (<see cref="NearestDepthShader"/>), to
/// see at a glance that part of the screen is empty in front of a ray. Level 0 has half the depth buffer's size.
/// </summary>
[ExcludeFromInterception]
internal sealed class NearestDepthPyramid : IDisposable
{
    private const i32 MostLevels = 7;
    private const u32 WorkgroupSize = 8;

    private readonly ResourceManager _loader;
    private readonly INearestDepthShader _shader;
    private readonly BindGroupLayout _layout;
    private readonly ComputePipeline _pipeline;
    private readonly LevelTexture _levels;
    private BindGroup[] _groups = []; // One per level; the first reads the depth buffer.
    private TextureView? _depth;

    public NearestDepthPyramid(ResourceManager loader, INearestDepthShader shader)
    {
        (_loader, _shader) = (loader, shader);
        _levels = new LevelTexture(loader, "Nearest Depth", TextureUsage.StorageBinding, MostLevels, TextureFormat.R32Float);
        var device = loader.Gpu.Device;
        _layout = shader.CreateBindGroupLayout0(device);
        using var pipelineLayout = shader.CreatePipelineLayout(device, _layout);
        using var module = shader.CreateShaderModule(device);
        _pipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
        {
            Label = "Nearest Depth",
            Layout = pipelineLayout,
            Compute = new ComputeState { Module = module, EntryPoint = shader.ComputeEntryPoint },
        });
    }

    /// <summary>All levels of the last <see cref="Build"/>.</summary>
    public TextureView View => _levels.View;

    public u32 LevelCount => (u32)_levels.Levels.Length;

    /// <summary>Makes the pyramid fit a depth buffer, so that <see cref="View"/> can be bound.</summary>
    public void EnsureSize(TextureView depth, u32 width, u32 height)
    {
        if (!_levels.EnsureSize(width, height) && ReferenceEquals(_depth, depth)) return;
        foreach (var group in _groups) _loader.Retire(group);
        _depth = depth;
        var levels = _levels.Levels;
        _groups = new BindGroup[levels.Length];
        for (var i = 0; i < _groups.Length; i++)
            _groups[i] = _shader.CreateBindGroup0(_loader.Gpu.Device, _layout, i == 0 ? depth : levels[i - 1], levels[i]);
    }

    /// <summary>Records filling every level from the depth buffer given to <see cref="EnsureSize"/>.</summary>
    public void Build(CommandEncoder commands, PassTimestampWrites? timestamps)
    {
        using var pass = commands.BeginComputePass(new ComputePassDescriptor { Label = "Nearest Depth", TimestampWrites = timestamps });
        pass.SetPipeline(_pipeline);
        for (var level = 0; level < _groups.Length; level++)
        {
            var (across, down) = _levels.SizeOf(level);
            pass.SetBindGroup(0, _groups[level]);
            pass.DispatchWorkgroups((across + WorkgroupSize - 1) / WorkgroupSize, (down + WorkgroupSize - 1) / WorkgroupSize, 1);
        }
    }

    public bool IsUpToDate(INearestDepthShader shader) => _shader == shader;

    public void Dispose()
    {
        foreach (var group in _groups) _loader.Retire(group);
        _groups = [];
        _levels.Dispose();
        _loader.Retire(_pipeline);
        _loader.Retire(_layout);
    }
}
