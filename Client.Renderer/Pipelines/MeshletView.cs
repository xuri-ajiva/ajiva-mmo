using System.Runtime.CompilerServices;
using Client.Renderer.Culling;
using Client.Renderer.Resources;
using Client.Wgsl;
using Interception;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Client.Renderer.Pipelines;

/// <summary>Which draws of a <see cref="MeshletView"/>.</summary>
[Flags]
internal enum MeshletPhases
{
    /// <summary>What <see cref="MeshletPipeline.Cull"/> kept.</summary>
    Early = 1,

    /// <summary>What <see cref="MeshletPipeline.CullHidden"/> found on its second look.</summary>
    Late = 2,

    All = Early | Late,
}

/// <summary>One view of the scene: what it may draw, and the small buffers of its culling.</summary>
[ExcludeFromInterception]
internal sealed class MeshletView : IDisposable
{
    private const u32 CountsHeader = 4; // firstBucketCount in the shaders

    // u32s in an arguments buffer ahead of the draws, and of one draw; see DrawArgumentsShader.Arguments.
    private const u32 FirstDraw = 8, DrawArgumentCount = 5;

    private readonly ResourceManager _loader;
    private readonly GpuScratchBuffer _batches, _counts, _arguments, _lateArguments;
    private u32[] _zeros = [];

    public MeshletView(ResourceManager loader, string label)
    {
        _loader = loader;
        Label = label;
        Uniforms = loader.CreateBuffer<InstanceCullShader.ViewUniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            $"{label} Uniforms");
        Occluders = loader.CreateBuffer<MeshletCullShader.Occluders>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            $"{label} Occluders");
        LateOccluders = loader.CreateBuffer<MeshletCullShader.Occluders>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            $"{label} Late Occluders");
        _batches = new GpuScratchBuffer(loader, $"{label} Batches", BufferUsage.Storage | BufferUsage.CopyDst);
        _counts = new GpuScratchBuffer(loader, $"{label} Counts", BufferUsage.Storage | BufferUsage.CopyDst);
        const BufferUsage argumentsUsage = BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopySrc;
        _arguments = new GpuScratchBuffer(loader, $"{label} Arguments", argumentsUsage);
        _lateArguments = new GpuScratchBuffer(loader, $"{label} Late Arguments", argumentsUsage);
        ChunkDispatch = CreateDispatch("Chunk Dispatch", 3);
        HiddenDispatch = CreateDispatch("Hidden Dispatch", 4);

        Buffer CreateDispatch(string name, u32 elements) => loader.Gpu.Device.CreateBuffer(new BufferDescriptor
        {
            Label = $"{label} {name}",
            Usage = BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopyDst,
            Size = elements * sizeof(u32),
        });
    }

    public string Label { get; }

    /// <summary>
    /// Fill before <see cref="MeshletPipeline.Cull"/>; unchanged until drawn, because the buckets name the pipelines.
    /// </summary>
    public MeshletDrawList Draws { get; } = new();

    internal bool Drawable { get; set; }
    internal bool LateDrawable { get; set; }
    internal AjivaBuffer<InstanceCullShader.ViewUniforms> Uniforms { get; }
    internal AjivaBuffer<MeshletCullShader.Occluders> Occluders { get; }
    internal AjivaBuffer<MeshletCullShader.Occluders> LateOccluders { get; }
    internal Buffer Batches { get; private set; } = null!;
    internal Buffer Counts { get; private set; } = null!;
    internal Buffer ChunkDispatch { get; }
    internal Buffer HiddenDispatch { get; }

    /// <summary>See <see cref="DrawArgumentsShader.Arguments"/>.</summary>
    internal Buffer Arguments { get; private set; } = null!;

    internal Buffer LateArguments { get; private set; } = null!;

    /// <summary>
    /// The visible meshlets and indices of the last <see cref="MeshletPipeline.Cull"/>, shared with other views.
    /// </summary>
    internal Buffer Visible { get; set; } = null!;

    internal Buffer Indices { get; set; } = null!;
    internal CullGroups? Groups { get; set; }

    internal void Write(Queue queue, InstanceCullShader.ViewUniforms uniforms, MeshletCullShader.Occluders occluders)
    {
        var counts = (i32)CountsHeader + Draws.Buckets.Length;
        if (_zeros.Length < counts) _zeros = new u32[counts * 2];
        Batches = _batches.Ensure((u64)Draws.Batches.Length * (u64)Unsafe.SizeOf<InstanceCullShader.Batch>());
        Counts = _counts.Ensure((u64)counts * sizeof(u32));
        Arguments = _arguments.Ensure(DrawOffset(Draws.Buckets.Length));
        LateArguments = _lateArguments.Ensure(DrawOffset(Draws.Buckets.Length));
        queue.WriteBuffer(Uniforms.Buffer, 0, new ReadOnlySpan<InstanceCullShader.ViewUniforms>(ref uniforms));
        queue.WriteBuffer(Occluders.Buffer, 0, new ReadOnlySpan<MeshletCullShader.Occluders>(ref occluders));
        queue.WriteBuffer(Batches, 0, Draws.Batches);
        queue.WriteBuffer<u32>(Counts, 0, _zeros.AsSpan(0, counts));
        queue.WriteBuffer<u32>(ChunkDispatch, 0, [MeshletPipeline.RowLength, 0, 1]);
        queue.WriteBuffer<u32>(HiddenDispatch, 0, [MeshletPipeline.RowLength, 0, 1, 0]);
    }

    internal void WriteLateOccluders(Queue queue, MeshletCullShader.Occluders occluders) =>
        queue.WriteBuffer(LateOccluders.Buffer, 0, new ReadOnlySpan<MeshletCullShader.Occluders>(ref occluders));

    /// <summary>Draws one bucket; the scene, its pipeline and textures must be bound.</summary>
    public void Draw(RenderPassEncoder pass, i32 bucket, MeshletPhases phases)
    {
        if (phases.HasFlag(MeshletPhases.Early)) pass.DrawIndexedIndirect(Arguments, DrawOffset(bucket));
        if (phases.HasFlag(MeshletPhases.Late) && LateDrawable) pass.DrawIndexedIndirect(LateArguments, DrawOffset(bucket));
    }

    /// <summary>Where a bucket's draw arguments lie in an arguments buffer.</summary>
    private static u64 DrawOffset(i32 bucket) => (FirstDraw + (u64)bucket * DrawArgumentCount) * sizeof(u32);

    internal void ReleaseGroups()
    {
        if (Groups is not { } groups) return;
        foreach (var group in (ReadOnlySpan<BindGroup>)[groups.Instances, groups.Meshlets, groups.Arguments,
                     groups.Indices, groups.Hidden, groups.LateArguments, groups.LateIndices]) _loader.Retire(group);
        Groups = null;
    }

    public void Dispose()
    {
        ReleaseGroups();
        Uniforms.Dispose();
        Occluders.Dispose();
        LateOccluders.Dispose();
        _batches.Dispose();
        _counts.Dispose();
        _arguments.Dispose();
        _lateArguments.Dispose();
        _loader.Retire(ChunkDispatch);
        _loader.Retire(HiddenDispatch);
    }

    /// <summary>What <see cref="CullGroups"/> bind that can be replaced, by growing or with a screen of another size.</summary>
    internal readonly record struct CullBuffers(MeshletPipeline Pipeline, TextureView Pyramid, Buffer Batches,
        Buffer Counts, Buffer Arguments, Buffer LateArguments, Buffer Instances, Buffer Meshlets, Buffer MeshletData,
        Buffer Chunks, Buffer Hidden, Buffer Visible, Buffer Indices);

    /// <summary>A bind group per dispatch of <see cref="MeshletPipeline"/>.</summary>
    internal sealed class CullGroups
    {
        public required CullBuffers Buffers { get; init; }
        public required BindGroup Instances { get; init; }
        public required BindGroup Meshlets { get; init; }
        public required BindGroup Arguments { get; init; }
        public required BindGroup Indices { get; init; }
        public required BindGroup Hidden { get; init; }
        public required BindGroup LateArguments { get; init; }
        public required BindGroup LateIndices { get; init; }
    }
}
