using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.Profiling;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.Wgsl;
using Engine.Interception;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Pipelines;

/// <summary>
/// Runs GPU linear-blend skinning and meshlet bounding-sphere updates for every animated entity once per frame,
/// writing deformed vertices directly into <see cref="SceneBuffers.Vertices"/> before shadows, probes, and camera
/// passes draw.
/// </summary>
[ExcludeFromInterception]
public sealed class SkinningPipeline : IDisposable
{
    private const u32 WorkgroupSize = 64;
    private const u32 RowLength = 256;

    private readonly ResourceManager _loader;
    private readonly ISkinningShader _skinningShader;
    private readonly ISkinningBoundsShader _boundsShader;
    private readonly BindGroupLayout _skinningLayout;
    private readonly BindGroupLayout _boundsLayout;
    private readonly ComputePipeline _skinningPipeline;
    private readonly ComputePipeline _boundsPipeline;

    private readonly GpuScratchBuffer _boneMatrices;
    private readonly GpuScratchBuffer _jobs;
    private readonly GpuScratchBuffer _workgroups;
    private readonly GpuScratchBuffer _skinnedMeshlets;
    private readonly Buffer _skinParams;
    private readonly Buffer _boundsParams;

    private readonly List<BoneMatrix> _boneScratch = [];
    private readonly List<SkinJob> _jobScratch = [];
    private readonly List<SkinWorkgroup> _workgroupScratch = [];
    private readonly List<u32> _meshletScratch = [];

    private BindGroup? _skinBindGroup;
    private (Buffer SkinVertices, Buffer Bones, Buffer Jobs, Buffer Workgroups, Buffer Vertices) _skinBound;
    private BindGroup? _boundsBindGroup;
    private (Buffer Indices, Buffer MeshletData, Buffer Vertices, Buffer Meshlets) _boundsBound;

    public SkinningPipeline(ResourceManager loader, ISkinningShader skinningShader, ISkinningBoundsShader boundsShader)
    {
        _loader = loader;
        _skinningShader = skinningShader;
        _boundsShader = boundsShader;

        var device = loader.Gpu.Device;
        _skinningLayout = skinningShader.CreateBindGroupLayout0(device);
        _boundsLayout = boundsShader.CreateBindGroupLayout0(device);
        using var skinLayout = skinningShader.CreatePipelineLayout(device, _skinningLayout);
        using var boundsLayout = boundsShader.CreatePipelineLayout(device, _boundsLayout);
        using var skinModule = skinningShader.CreateShaderModule(device);
        using var boundsModule = boundsShader.CreateShaderModule(device);

        _skinningPipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
        {
            Label = "Skinning Pipeline",
            Layout = skinLayout,
            Compute = new ComputeState { Module = skinModule, EntryPoint = skinningShader.ComputeEntryPoint },
        });
        _boundsPipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
        {
            Label = "Skinning Bounds Pipeline",
            Layout = boundsLayout,
            Compute = new ComputeState { Module = boundsModule, EntryPoint = boundsShader.ComputeEntryPoint },
        });

        _boneMatrices = new GpuScratchBuffer(loader, "Skinning Bone Matrices", BufferUsage.Storage | BufferUsage.CopyDst);
        _jobs = new GpuScratchBuffer(loader, "Skinning Jobs", BufferUsage.Storage | BufferUsage.CopyDst);
        _workgroups = new GpuScratchBuffer(loader, "Skinning Workgroups", BufferUsage.Storage | BufferUsage.CopyDst);
        _skinnedMeshlets = new GpuScratchBuffer(loader, "Skinning Meshlet Indices", BufferUsage.Storage | BufferUsage.CopyDst);

        _skinParams = device.CreateBuffer(new BufferDescriptor
        {
            Label = "Skinning Params",
            Usage = BufferUsage.Uniform | BufferUsage.CopyDst,
            Size = (u64)Unsafe.SizeOf<SkinDispatchParams>(),
        });
        _boundsParams = device.CreateBuffer(new BufferDescriptor
        {
            Label = "Skinning Bounds Params",
            Usage = BufferUsage.Uniform | BufferUsage.CopyDst,
            Size = (u64)Unsafe.SizeOf<SkinDispatchParams>(),
        });
    }

    public bool IsUpToDate(ISkinningShader skinningShader, ISkinningBoundsShader boundsShader) =>
        _skinningShader == skinningShader && _boundsShader == boundsShader;

    public i32 QueuedJobs => _jobScratch.Count;

    public void BeginFrame()
    {
        _boneScratch.Clear();
        _jobScratch.Clear();
        _workgroupScratch.Clear();
        _meshletScratch.Clear();
    }

    /// <summary>Queues one animated instance for skinning and updates its coarse object-space bounds.</summary>
    public void Queue(
        PbrMesh restMesh,
        PbrMesh destMesh,
        ReadOnlySpan<Matrix4x4> skinMatrices,
        (Vector3 Center, f32 Radius) poseBounds)
    {
        var skin = restMesh.Skin ?? throw new InvalidOperationException($"Mesh {restMesh.Name} has no skinning data.");
        destMesh.UpdateBounds(poseBounds.Center, poseBounds.Radius);

        var boneOffset = (u32)_boneScratch.Count;
        for (var i = 0; i < skinMatrices.Length; i++)
            _boneScratch.Add(BoneMatrix.FromMatrix(skinMatrices[i]));

        var jobIndex = (u32)_jobScratch.Count;
        var vertexCount = restMesh.Geometry.Vertices.Count;
        _jobScratch.Add(new SkinJob(
            restMesh.Geometry.Vertices.First,
            skin.SkinVertices.First,
            destMesh.Geometry.Vertices.First,
            boneOffset,
            vertexCount,
            0, 0, 0));

        for (var first = 0u; first < vertexCount; first += WorkgroupSize)
            _workgroupScratch.Add(new SkinWorkgroup(jobIndex, first));

        var firstMeshlet = destMesh.Geometry.Meshlets.First;
        var meshletCount = destMesh.Geometry.Meshlets.Count;
        for (var i = 0u; i < meshletCount; i++)
            _meshletScratch.Add(firstMeshlet + i);
    }

    /// <summary>Uploads queued bone palettes and dispatches vertex skinning followed by meshlet bounds updates.</summary>
    public void Dispatch(CommandEncoder commands, Queue queue, GpuTimer? timer = null)
    {
        if (_jobScratch.Count == 0) return;

        var bonesBuffer = Upload(_boneMatrices, queue, CollectionsMarshal.AsSpan(_boneScratch));
        var jobsBuffer = Upload(_jobs, queue, CollectionsMarshal.AsSpan(_jobScratch));
        var workgroupsBuffer = Upload(_workgroups, queue, CollectionsMarshal.AsSpan(_workgroupScratch));
        var meshletIndicesBuffer = Upload(_skinnedMeshlets, queue, CollectionsMarshal.AsSpan(_meshletScratch));

        var wgCount = (u32)_workgroupScratch.Count;
        var skinParams = new SkinDispatchParams(wgCount, 0, 0, 0);
        queue.WriteBuffer(_skinParams, 0, new ReadOnlySpan<SkinDispatchParams>(ref skinParams));

        var meshletCount = (u32)_meshletScratch.Count;
        var boundsParams = new SkinDispatchParams(meshletCount, 0, 0, 0);
        queue.WriteBuffer(_boundsParams, 0, new ReadOnlySpan<SkinDispatchParams>(ref boundsParams));

        var scene = _loader.SceneBuffers;
        var skinBindGroup = GetSkinBindGroup(scene.SkinVertices.Buffer, bonesBuffer, jobsBuffer, workgroupsBuffer,
            scene.Vertices.Buffer);
        using (var pass = commands.BeginComputePass(new ComputePassDescriptor
               {
                   Label = "Skinning Pass",
                   TimestampWrites = timer?.Pass(RenderPassNames.Skinning),
               }))
        {
            pass.SetPipeline(_skinningPipeline);
            pass.SetBindGroup(0, skinBindGroup);
            var (gx, gy) = Grid2D(wgCount);
            pass.DispatchWorkgroups(gx, gy, 1);
        }

        if (meshletCount == 0) return;

        // Separate compute pass on the same encoder guarantees visibility of SceneBuffers.Vertices writes.
        var boundsBindGroup = GetBoundsBindGroup(meshletIndicesBuffer, scene.MeshletData.Buffer, scene.Vertices.Buffer,
            scene.Meshlets.Buffer);
        using (var pass = commands.BeginComputePass(new ComputePassDescriptor
               {
                   Label = "Skinning Bounds Pass",
                   TimestampWrites = timer?.Pass(RenderPassNames.Skinning),
               }))
        {
            pass.SetPipeline(_boundsPipeline);
            pass.SetBindGroup(0, boundsBindGroup);
            var boundsGroups = (meshletCount + WorkgroupSize - 1) / WorkgroupSize;
            var (bx, by) = Grid2D(boundsGroups);
            pass.DispatchWorkgroups(bx, by, 1);
        }
    }

    private BindGroup GetSkinBindGroup(Buffer skinVertices, Buffer bones, Buffer jobs, Buffer workgroups, Buffer vertices)
    {
        var key = (skinVertices, bones, jobs, workgroups, vertices);
        if (_skinBindGroup is not null && _skinBound == key) return _skinBindGroup;
        if (_skinBindGroup is not null) _loader.Retire(_skinBindGroup);

        _skinBound = key;
        return _skinBindGroup = _skinningShader.CreateBindGroup0(
            _loader.Gpu.Device, _skinningLayout, _skinParams, skinVertices, bones, jobs, workgroups, vertices);
    }

    private BindGroup GetBoundsBindGroup(Buffer indices, Buffer meshletData, Buffer vertices, Buffer meshlets)
    {
        var key = (indices, meshletData, vertices, meshlets);
        if (_boundsBindGroup is not null && _boundsBound == key) return _boundsBindGroup;
        if (_boundsBindGroup is not null) _loader.Retire(_boundsBindGroup);

        _boundsBound = key;
        return _boundsBindGroup = _boundsShader.CreateBindGroup0(
            _loader.Gpu.Device, _boundsLayout, _boundsParams, indices, meshletData, vertices, meshlets);
    }

    private static Buffer Upload<T>(GpuScratchBuffer scratch, Queue queue, ReadOnlySpan<T> items) where T : unmanaged
    {
        var bytes = (u64)items.Length * (u64)Unsafe.SizeOf<T>();
        var buffer = scratch.Ensure(bytes);
        if (!items.IsEmpty) queue.WriteBuffer(buffer, 0, items);
        return buffer;
    }

    private static (u32 X, u32 Y) Grid2D(u32 totalWorkgroups) =>
        totalWorkgroups <= RowLength
            ? (totalWorkgroups, 1u)
            : (RowLength, (totalWorkgroups + RowLength - 1) / RowLength);

    public void Dispose()
    {
        if (_skinBindGroup is not null) _loader.Retire(_skinBindGroup);
        if (_boundsBindGroup is not null) _loader.Retire(_boundsBindGroup);
        _loader.Retire(_skinningPipeline);
        _loader.Retire(_boundsPipeline);
        _loader.Retire(_skinningLayout);
        _loader.Retire(_boundsLayout);
        _boneMatrices.Dispose();
        _jobs.Dispose();
        _workgroups.Dispose();
        _skinnedMeshlets.Dispose();
        _loader.Retire(_skinParams);
        _loader.Retire(_boundsParams);
    }
}
