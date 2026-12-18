using System.Runtime.CompilerServices;
using Client.Renderer.Culling;
using Client.Renderer.Resources;
using Client.Wgsl;
using Interception;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Client.Renderer.Pipelines;

/// <summary>One view of the scene: what it may draw, and the small buffers of its culling.</summary>
[ExcludeFromInterception]
internal sealed class MeshletView : IDisposable
{
    /// <summary>u32s of one draw's arguments, and of what <see cref="DrawArgumentsShader"/> puts ahead of them.</summary>
    private const u32 DrawArgumentCount = 5;

    private const u32 CountsHeader = 4; // firstBucketCount in the shaders

    private readonly ResourceManager _loader;
    private readonly GpuScratchBuffer _batches, _counts, _arguments;
    private u32[] _zeros = [];

    public MeshletView(ResourceManager loader, string label)
    {
        _loader = loader;
        Label = label;
        Uniforms = loader.CreateBuffer<InstanceCullShader.ViewUniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            $"{label} Uniforms");
        _batches = new GpuScratchBuffer(loader, $"{label} Batches", BufferUsage.Storage | BufferUsage.CopyDst);
        _counts = new GpuScratchBuffer(loader, $"{label} Counts", BufferUsage.Storage | BufferUsage.CopyDst);
        _arguments = new GpuScratchBuffer(loader, $"{label} Arguments",
            BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopySrc);
        ChunkDispatch = loader.Gpu.Device.CreateBuffer(new BufferDescriptor
        {
            Label = $"{label} Chunk Dispatch",
            Usage = BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopyDst,
            Size = 3 * sizeof(u32),
        });
    }

    public string Label { get; }

    /// <summary>Fill before <see cref="MeshletPipeline.Cull"/>; unchanged until drawn, because the buckets name the pipelines.</summary>
    public MeshletDrawList Draws { get; } = new();

    internal bool Drawable { get; set; }
    internal AjivaBuffer<InstanceCullShader.ViewUniforms> Uniforms { get; }
    internal Buffer Batches { get; private set; } = null!;
    internal Buffer Counts { get; private set; } = null!;
    internal Buffer ChunkDispatch { get; }

    /// <summary>See <see cref="DrawArgumentsShader.Arguments"/>.</summary>
    internal Buffer Arguments { get; private set; } = null!;

    /// <summary>The visible meshlets and indices of the last <see cref="MeshletPipeline.Cull"/>, shared with other views.</summary>
    internal Buffer Visible { get; set; } = null!;

    internal Buffer Indices { get; set; } = null!;
    internal CullGroups? Groups { get; set; }

    internal void Write(Queue queue, InstanceCullShader.ViewUniforms uniforms)
    {
        var counts = (i32)CountsHeader + Draws.Buckets.Length;
        if (_zeros.Length < counts) _zeros = new u32[counts * 2];
        Batches = _batches.Ensure((u64)Draws.Batches.Length * (u64)Unsafe.SizeOf<InstanceCullShader.Batch>());
        Counts = _counts.Ensure((u64)counts * sizeof(u32));
        Arguments = _arguments.Ensure(DrawOffset(Draws.Buckets.Length));
        queue.WriteBuffer(Uniforms.Buffer, 0, new ReadOnlySpan<InstanceCullShader.ViewUniforms>(ref uniforms));
        queue.WriteBuffer(Batches, 0, Draws.Batches);
        queue.WriteBuffer<u32>(Counts, 0, _zeros.AsSpan(0, counts));
        queue.WriteBuffer<u32>(ChunkDispatch, 0, [MeshletPipeline.RowLength, 0, 1]);
    }

    /// <summary>Draws one bucket; the scene, its pipeline and textures must be bound.</summary>
    public void Draw(RenderPassEncoder pass, i32 bucket) => pass.DrawIndexedIndirect(Arguments, DrawOffset(bucket));

    internal void ReleaseGroups(ResourceManager loader)
    {
        if (Groups is not { } groups) return;
        loader.Retire(groups.Instances);
        loader.Retire(groups.Meshlets);
        loader.Retire(groups.Arguments);
        loader.Retire(groups.Indices);
        Groups = null;
    }

    public void Dispose()
    {
        ReleaseGroups(_loader);
        Uniforms.Dispose();
        _batches.Dispose();
        _counts.Dispose();
        _arguments.Dispose();
        _loader.Retire(ChunkDispatch);
    }

    /// <summary>What <see cref="CullGroups"/> bind; growing any of them needs new groups.</summary>
    internal readonly record struct CullBuffers(MeshletPipeline Pipeline, Buffer Uniforms, Buffer Batches, Buffer Counts,
        Buffer ChunkDispatch, Buffer Arguments, Buffer Instances, Buffer Meshlets, Buffer Triangles, Buffer Chunks,
        Buffer Visible, Buffer Indices);

    internal sealed record CullGroups(CullBuffers Buffers, BindGroup Instances, BindGroup Meshlets,
        BindGroup Arguments, BindGroup Indices);

    /// <summary>Where bucket <paramref name="bucket"/>'s draw arguments lie in <see cref="Arguments"/>.</summary>
    private static u64 DrawOffset(i32 bucket) => ((u64)bucket + 1) * DrawArgumentCount * sizeof(u32);
}
