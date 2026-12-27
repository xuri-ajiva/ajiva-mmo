using System.Numerics;
using System.Runtime.CompilerServices;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Pipelines;
using Engine.Client.Renderer.Profiling;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.VirtualFramebuffers;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using GlmSharp;
using Engine.Interception;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Particles;

internal readonly record struct ParticleShaders(
    IParticleEmitShader Emit,
    IParticleSimulateShader Simulate,
    IParticleLightAccumShader LightAccum,
    IParticleLightBuildShader LightBuild,
    IParticleLightResolveShader LightResolve,
    IParticleLightShadowShader LightShadow,
    IParticleSolidShader Solid,
    IParticleRenderShader Render)
{
    public static ParticleShaders From(IShaderManager shaders) => new(
        shaders.GetCurrentShader<IParticleEmitShader>(),
        shaders.GetCurrentShader<IParticleSimulateShader>(),
        shaders.GetCurrentShader<IParticleLightAccumShader>(),
        shaders.GetCurrentShader<IParticleLightBuildShader>(),
        shaders.GetCurrentShader<IParticleLightResolveShader>(),
        shaders.GetCurrentShader<IParticleLightShadowShader>(),
        shaders.GetCurrentShader<IParticleSolidShader>(),
        shaders.GetCurrentShader<IParticleRenderShader>());
}

/// <summary>
/// GPU compute emission, simulation (with depth-buffer collision, per-particle lighting and volumetric fog),
/// 3-tier world-snapped particle light clustering, and split solid/transparent rendering for <see cref="ParticleSystem"/>.
/// </summary>
[ExcludeFromInterception]
internal sealed class ParticlePipeline : IDisposable
{
    public const u32 MaxParticleLights = 64;

    private const u32 WorkgroupSize = 64;
    private const u32 MaxRequests = 1024;
    private const u32 MaxSubCount = 64;
    // [0..3]: soft DrawIndirect, [4]: deadCount, [5..6]: subRequestCounts, [7]: pad, [8..11]: solid DrawIndirect.
    private const u32 CounterCount = 12;
    private static readonly u64 CountersSize = CounterCount * sizeof(u32);
    private const u32 LightCellCount = 896; // 384 (8x6x8) + 256 (8x4x8) + 256 (8x4x8)
    private const u32 LightCellWords = 9;
    private static readonly u64 LightCellsSize = (u64)LightCellCount * LightCellWords * sizeof(u32);
    private static readonly u64 LightCandidatesSize = (u64)LightCellCount * (u64)Unsafe.SizeOf<ParticleLightCandidate>();
    private static readonly u64 ResolvedLightsSize = (u64)MaxParticleLights * (u64)Unsafe.SizeOf<LightData>();
    private const u32 LightCounterCount = 4;
    private static readonly u64 LightCountersSize = LightCounterCount * sizeof(u32);

    private readonly ResourceManager _loader;
    private readonly ParticleShaders _shaders;
    private readonly GBuffer _gBuffer;

    private readonly BindGroupLayout _emitLayout, _simPoolLayout, _simSceneLayout;
    private readonly BindGroupLayout _lightAccumLayout, _lightBuildLayout, _lightResolveLayout, _lightShadowLayout;
    private readonly BindGroupLayout _solidLayout, _renderLayout;
    private readonly ComputePipeline _emitPipeline, _simPipeline;
    private readonly ComputePipeline _lightAccumPipeline, _lightBuildPipeline, _lightResolvePipeline, _lightShadowPipeline;
    private readonly RenderPipeline _solidPipeline, _renderPipeline;

    private readonly AjivaBuffer<ParticleEmitUniforms> _emitBatchUniforms, _emitSubUniforms;
    private ParticleSystem? _simulated;
    private readonly AjivaBuffer<ParticleSimUniforms> _simUniforms;
    private readonly AjivaBuffer<ParticleLightUniforms> _lightUniforms;
    private readonly AjivaBuffer<ParticleLightShadowUniforms> _lightShadowUniforms;
    private readonly GpuScratchBuffer _lightSources;
    // One for each of the resolved buffers, which take turns.
    private readonly BindGroup?[] _lightShadowGroups = new BindGroup?[2];
    private readonly (Buffer, Buffer, Buffer)[] _lightShadowKeys = new (Buffer, Buffer, Buffer)[2];
    private readonly AjivaBuffer<ParticleTypeGpu> _typesBuffer;
    private readonly GpuScratchBuffer _batchesBuffer, _stirsBuffer;
    private readonly Buffer _counters, _readback, _requests;
    private readonly Buffer _lightCells, _lightCandidates, _lightCounters, _lightCountersReadback;
    private readonly Buffer[] _resolvedLights;
    private readonly BindGroup[] _lightBuildGroups, _lightResolveGroups;
    private readonly RenderTexture _particleLight;
    private readonly Texture _fallbackLight;
    private readonly TextureView _fallbackLightView;

    private u32 _capacity;
    private Buffer? _particles, _deadList, _aliveList;
    private BindGroup? _emitBatchGroup, _emitSubGroup, _simPoolGroup, _simSceneGroup;
    private BindGroup? _lightAccumGroup, _solidGroup, _renderGroup;
    private (Buffer Particles, Buffer Dead, Buffer Batches, u64 BatchesSize)? _emitBatchKey, _emitSubKey;
    private (Buffer Particles, Buffer Dead, Buffer Alive, Buffer Stirs, u64 StirsSize)? _simPoolKey;
    private SimSceneKey? _simSceneKey;
    private (Buffer Particles, Buffer Alive)? _lightAccumKey, _solidKey;
    private (Buffer Particles, Buffer Alive, TextureView Depth)? _renderKey;

    private u32 _subRequestParity;
    private i32 _lightParity;
    private bool _hadSimulated;
    private u32 _frameCounter;
    private Task<MapAsyncStatus>? _readingStats;
    private Task<MapAsyncStatus>? _readingLightStats;
    private u32 _latestActiveLights;

    private readonly record struct SimSceneKey(
        Buffer Scene, u64 SceneOffset, u64 SceneSize,
        TextureView Depth,
        Buffer Lights, u64 LightsSize,
        Buffer Clusters, u64 ClustersSize,
        Buffer ShadowUniforms, u64 ShadowOffset, u64 ShadowSize,
        TextureView ShadowMap, Sampler ShadowSampler,
        TextureView GlassMap, Sampler GlassSampler,
        Buffer SkyDiffuse,
        Buffer FogUniforms, u64 FogOffset, u64 FogSize,
        TextureView FogView, Sampler FogSampler);

    public ParticlePipeline(ResourceManager loader, ParticleShaders shaders, GBuffer gBuffer)
    {
        (_loader, _shaders, _gBuffer) = (loader, shaders, gBuffer);
        var device = loader.Gpu.Device;

        _emitLayout = shaders.Emit.CreateBindGroupLayout0(device,
            particlesMinSize: 0, deadListMinSize: 0, countersMinSize: 0, typesMinSize: 0,
            batchesMinSize: 0, requestsMinSize: 0);
        _simPoolLayout = shaders.Simulate.CreateBindGroupLayout0(device,
            particlesMinSize: 0, deadListMinSize: 0, aliveListMinSize: 0, countersMinSize: 0,
            typesMinSize: 0, requestsMinSize: 0, stirsMinSize: 0);
        _simSceneLayout = shaders.Simulate.CreateBindGroupLayout1(device,
            lightsBufferMinSize: 0, clusterLightsMinSize: 0);
        _lightAccumLayout = shaders.LightAccum.CreateBindGroupLayout0(device,
            particlesMinSize: 0, aliveListMinSize: 0, countersMinSize: 0, typesMinSize: 0, lightCellsMinSize: 0);
        _lightBuildLayout = shaders.LightBuild.CreateBindGroupLayout0(device,
            lightCellsMinSize: 0, candidatesMinSize: 0, lightCountersMinSize: 0, outLightsMinSize: 0);
        _lightResolveLayout = shaders.LightResolve.CreateBindGroupLayout0(device,
            candidatesMinSize: 0, lightCountersMinSize: 0, prevLightsMinSize: 0, outLightsMinSize: 0);
        _lightShadowLayout = shaders.LightShadow.CreateBindGroupLayout0(device);
        _solidLayout = shaders.Solid.CreateBindGroupLayout0(device,
            particlesMinSize: 0, aliveListMinSize: 0, typesMinSize: 0);
        _renderLayout = shaders.Render.CreateBindGroupLayout0(device,
            particlesMinSize: 0, aliveListMinSize: 0, typesMinSize: 0);

        _emitPipeline = CreateCompute(device, "Particles: Emit", shaders.Emit.CreatePipelineLayout(device, _emitLayout),
            shaders.Emit.CreateShaderModule(device), shaders.Emit.ComputeEntryPoint);
        _simPipeline = CreateCompute(device, "Particles: Simulate",
            shaders.Simulate.CreatePipelineLayout(device, _simPoolLayout, _simSceneLayout),
            shaders.Simulate.CreateShaderModule(device), shaders.Simulate.ComputeEntryPoint);
        _lightAccumPipeline = CreateCompute(device, "Particles: Light Accum",
            shaders.LightAccum.CreatePipelineLayout(device, _lightAccumLayout),
            shaders.LightAccum.CreateShaderModule(device), shaders.LightAccum.ComputeEntryPoint);
        _lightBuildPipeline = CreateCompute(device, "Particles: Light Build",
            shaders.LightBuild.CreatePipelineLayout(device, _lightBuildLayout),
            shaders.LightBuild.CreateShaderModule(device), shaders.LightBuild.ComputeEntryPoint);
        _lightResolvePipeline = CreateCompute(device, "Particles: Light Resolve",
            shaders.LightResolve.CreatePipelineLayout(device, _lightResolveLayout),
            shaders.LightResolve.CreateShaderModule(device), shaders.LightResolve.ComputeEntryPoint);
        _lightShadowPipeline = CreateCompute(device, "Particles: Light Shadows",
            shaders.LightShadow.CreatePipelineLayout(device, _lightShadowLayout),
            shaders.LightShadow.CreateShaderModule(device), shaders.LightShadow.ComputeEntryPoint);

        using (var layout = shaders.Solid.CreatePipelineLayout(device, _solidLayout))
        using (var module = shaders.Solid.CreateShaderModule(device))
            _solidPipeline = device.CreateRenderPipelineSync(new RenderPipelineDescriptor
            {
                Label = "Particles: Solid",
                Layout = layout,
                Vertex = new VertexState { Module = module, EntryPoint = shaders.Solid.VertexEntryPoint },
                Primitive = new PrimitiveState
                {
                    Topology = PrimitiveTopology.TriangleList,
                    FrontFace = FrontFace.CCW,
                    CullMode = CullMode.None,
                },
                DepthStencil = new DepthStencilState
                {
                    Format = gBuffer.DepthStencilFormat,
                    DepthCompare = CompareFunction.GreaterEqual,
                    DepthWriteEnabled = OptionalBool.True,
                    StencilFront = new StencilFaceState { Compare = CompareFunction.Always },
                    StencilBack = new StencilFaceState { Compare = CompareFunction.Always },
                },
                Fragment = new FragmentState
                {
                    Module = module,
                    EntryPoint = shaders.Solid.FragmentEntryPoint,
                    Targets = [new ColorTargetState { Format = gBuffer.EmissiveFormat, WriteMask = ColorWriteMask.All }],
                },
            });

        using (var layout = shaders.Render.CreatePipelineLayout(device, _renderLayout))
        using (var module = shaders.Render.CreateShaderModule(device))
        {
            var add = new BlendComponent
                { SrcFactor = BlendFactor.One, DstFactor = BlendFactor.One, Operation = BlendOperation.Add };
            var letThrough = new BlendComponent
                { SrcFactor = BlendFactor.Zero, DstFactor = BlendFactor.OneMinusSrc, Operation = BlendOperation.Add };
            _renderPipeline = device.CreateRenderPipelineSync(new RenderPipelineDescriptor
            {
                Label = "Particles: Render",
                Layout = layout,
                Vertex = new VertexState { Module = module, EntryPoint = shaders.Render.VertexEntryPoint },
                Primitive = new PrimitiveState
                {
                    Topology = PrimitiveTopology.TriangleList,
                    FrontFace = FrontFace.CCW,
                    CullMode = CullMode.None,
                },
                DepthStencil = new DepthStencilState
                {
                    Format = gBuffer.DepthStencilFormat,
                    DepthCompare = CompareFunction.GreaterEqual,
                    DepthWriteEnabled = OptionalBool.False,
                    StencilFront = new StencilFaceState { Compare = CompareFunction.Always },
                    StencilBack = new StencilFaceState { Compare = CompareFunction.Always },
                },
                Fragment = new FragmentState
                {
                    Module = module,
                    EntryPoint = shaders.Render.FragmentEntryPoint,
                    Targets =
                    [
                        new ColorTargetState
                        {
                            Format = gBuffer.AccumChannelFormat, WriteMask = ColorWriteMask.All,
                            Blend = new BlendState { Color = add, Alpha = add },
                        },
                        new ColorTargetState
                        {
                            Format = gBuffer.RevealChannelFormat, WriteMask = ColorWriteMask.Red,
                            Blend = new BlendState { Color = letThrough, Alpha = add },
                        },
                        new ColorTargetState
                        {
                            Format = TextureFormat.RGBA16Float, WriteMask = ColorWriteMask.All,
                            Blend = new BlendState { Color = add, Alpha = add },
                        },
                    ],
                },
            });
        }

        _emitBatchUniforms = loader.CreateBuffer<ParticleEmitUniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            "Particle Emit Batch Uniforms");
        _emitSubUniforms = loader.CreateBuffer<ParticleEmitUniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            "Particle Emit Sub Uniforms");
        _simUniforms = loader.CreateBuffer<ParticleSimUniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            "Particle Sim Uniforms");
        _lightUniforms = loader.CreateBuffer<ParticleLightUniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            "Particle Light Uniforms");
        _lightShadowUniforms = loader.CreateBuffer<ParticleLightShadowUniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            "Particle Light Shadow Uniforms");
        _lightSources = new GpuScratchBuffer(loader, "Particle Light Sources", BufferUsage.Storage | BufferUsage.CopyDst);
        _typesBuffer = loader.CreateBuffer<ParticleTypeGpu>(BufferUsage.Storage | BufferUsage.CopyDst,
            ParticleSystem.MaxTypes, "Particle Types");
        _batchesBuffer = new GpuScratchBuffer(loader, "Particle Emit Batches", BufferUsage.Storage | BufferUsage.CopyDst);
        _stirsBuffer = new GpuScratchBuffer(loader, "Particle Stir Impulses", BufferUsage.Storage | BufferUsage.CopyDst);
        _counters = device.CreateBuffer(new BufferDescriptor
        {
            Label = "Particle Counters",
            Usage = BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopyDst | BufferUsage.CopySrc,
            Size = CountersSize,
        });
        _readback = device.CreateBuffer(new BufferDescriptor
        {
            Label = "Particle Counters Readback",
            Usage = BufferUsage.MapRead | BufferUsage.CopyDst,
            Size = CountersSize,
        });
        _requests = device.CreateBuffer(new BufferDescriptor
        {
            Label = "Particle Sub Requests",
            Usage = BufferUsage.Storage | BufferUsage.CopyDst,
            Size = (u64)(2 * MaxRequests) * (u64)Unsafe.SizeOf<ParticleSubRequest>(),
        });
        _lightCells = device.CreateBuffer(new BufferDescriptor
        {
            Label = "Particle Light Cells",
            Usage = BufferUsage.Storage | BufferUsage.CopyDst,
            Size = LightCellsSize,
        });
        _lightCandidates = device.CreateBuffer(new BufferDescriptor
        {
            Label = "Particle Light Candidates",
            Usage = BufferUsage.Storage,
            Size = LightCandidatesSize,
        });
        _lightCounters = device.CreateBuffer(new BufferDescriptor
        {
            Label = "Particle Light Counters",
            Usage = BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc,
            Size = LightCountersSize,
        });
        _lightCountersReadback = device.CreateBuffer(new BufferDescriptor
        {
            Label = "Particle Light Counters Readback",
            Usage = BufferUsage.MapRead | BufferUsage.CopyDst,
            Size = LightCountersSize,
        });
        _resolvedLights =
        [
            device.CreateBuffer(new BufferDescriptor
            {
                Label = "Particle Resolved Lights A",
                Usage = BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc,
                Size = ResolvedLightsSize,
            }),
            device.CreateBuffer(new BufferDescriptor
            {
                Label = "Particle Resolved Lights B",
                Usage = BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc,
                Size = ResolvedLightsSize,
            }),
        ];
        ClearResolvedLights(loader.Gpu.Queue);

        _lightBuildGroups =
        [
            shaders.LightBuild.CreateBindGroup0(device, _lightBuildLayout, _lightUniforms.Buffer, _lightCells,
                _lightCandidates, _lightCounters, _resolvedLights[0],
                ubOffset: _lightUniforms.OffsetBytes, ubSize: _lightUniforms.Size),
            shaders.LightBuild.CreateBindGroup0(device, _lightBuildLayout, _lightUniforms.Buffer, _lightCells,
                _lightCandidates, _lightCounters, _resolvedLights[1],
                ubOffset: _lightUniforms.OffsetBytes, ubSize: _lightUniforms.Size),
        ];
        _lightResolveGroups =
        [
            shaders.LightResolve.CreateBindGroup0(device, _lightResolveLayout, _lightUniforms.Buffer, _lightCandidates,
                _lightCounters, _resolvedLights[1], _resolvedLights[0],
                ubOffset: _lightUniforms.OffsetBytes, ubSize: _lightUniforms.Size),
            shaders.LightResolve.CreateBindGroup0(device, _lightResolveLayout, _lightUniforms.Buffer, _lightCandidates,
                _lightCounters, _resolvedLights[0], _resolvedLights[1],
                ubOffset: _lightUniforms.OffsetBytes, ubSize: _lightUniforms.Size),
        ];

        _particleLight = RenderTexture.Create(loader, TextureFormat.RGBA16Float, label: "ParticleLight");
        _fallbackLight = device.CreateTexture(new TextureDescriptor
        {
            Label = "ParticleLight Fallback",
            Usage = TextureUsage.TextureBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(1, 1, 1),
            Format = TextureFormat.RGBA16Float,
            MipLevelCount = 1,
            SampleCount = 1,
        });
        _fallbackLightView = _fallbackLight.CreateView();
    }

    private static ComputePipeline CreateCompute(Device device, string label, PipelineLayout layout, ShaderModule module,
        string entryPoint)
    {
        using (layout)
        using (module)
            return device.CreateComputePipelineSync(new ComputePipelineDescriptor
            {
                Label = label,
                Layout = layout,
                Compute = new ComputeState { Module = module, EntryPoint = entryPoint },
            });
    }

    /// <summary>Additive HDR light written by <see cref="DrawTransparent"/> this frame, or a 1x1 black fallback.</summary>
    public TextureView ParticleLightView =>
        HasActiveLight && _particleLight.TryGetTargets(out var target) ? target.View : _fallbackLightView;

    /// <summary>True when <see cref="DrawTransparent"/> wrote to the particle light target this frame.</summary>
    public bool HasActiveLight { get; private set; }

    /// <summary>True when there is a frame of particle lights for <see cref="PlaceLights"/>.</summary>
    public bool HasResolvedLights { get; private set; }

    /// <summary>Writes the last frame's <see cref="MaxParticleLights"/> lights, some of them off, into the lights of this one.</summary>
    /// <param name="sources">See <see cref="ParticleLightShadowShader"/>.</param>
    public void PlaceLights(CommandEncoder commands, Queue queue, Buffer lights, u32 firstLight, ReadOnlySpan<LightData> sources)
    {
        var uniforms = new ParticleLightShadowUniforms(firstLight, (u32)sources.Length, 0, 0);
        queue.WriteBuffer(_lightShadowUniforms.Buffer, _lightShadowUniforms.OffsetBytes,
            new ReadOnlySpan<ParticleLightShadowUniforms>(ref uniforms));
        var sourcesBuffer = _lightSources.Ensure((u64)Math.Max(sources.Length, 1) * (u64)Unsafe.SizeOf<LightData>());
        if (!sources.IsEmpty) queue.WriteBuffer(sourcesBuffer, 0, sources);

        var key = (_resolvedLights[_lightParity], sourcesBuffer, lights);
        ref var group = ref _lightShadowGroups[_lightParity];
        if (group is null || _lightShadowKeys[_lightParity] != key)
        {
            if (group is not null) _loader.Retire(group);
            group = _shaders.LightShadow.CreateBindGroup0(_loader.Gpu.Device, _lightShadowLayout,
                _lightShadowUniforms.Buffer, key.Item1, sourcesBuffer, lights,
                ubOffset: _lightShadowUniforms.OffsetBytes, ubSize: _lightShadowUniforms.Size);
            _lightShadowKeys[_lightParity] = key;
        }

        using var pass = commands.BeginComputePass(new ComputePassDescriptor { Label = "Particles: Light Shadows" });
        pass.SetPipeline(_lightShadowPipeline);
        pass.SetBindGroup(0, group);
        pass.DispatchWorkgroups(MaxParticleLights / WorkgroupSize, 1, 1);
    }

    private void ClearResolvedLights(Queue queue)
    {
        var empty = new LightData[MaxParticleLights];
        for (var i = 0; i < empty.Length; i++) empty[i] = new LightData { Type = 1, Radius = 0f };
        queue.WriteBuffer(_resolvedLights[0], 0, (ReadOnlySpan<LightData>)empty);
        queue.WriteBuffer(_resolvedLights[1], 0, (ReadOnlySpan<LightData>)empty);
        HasResolvedLights = false;
        _latestActiveLights = 0;
    }

    private void EnsurePool(Queue queue, u32 requestedCapacity, bool forceReset)
    {
        var capacity = Math.Clamp(requestedCapacity, 1024u, 1_048_576u);
        var resized = _particles is null || _capacity != capacity;
        if (!resized && !forceReset) return;

        var device = _loader.Gpu.Device;
        if (resized)
        {
            ReleasePool();
            _capacity = capacity;
            _particles = device.CreateBuffer(new BufferDescriptor
            {
                Label = "Particle Pool",
                Usage = BufferUsage.Storage | BufferUsage.CopyDst,
                Size = (u64)capacity * (u64)Unsafe.SizeOf<Particle>(),
            });
            _deadList = device.CreateBuffer(new BufferDescriptor
            {
                Label = "Particle Dead List",
                Usage = BufferUsage.Storage | BufferUsage.CopyDst,
                Size = (u64)capacity * sizeof(u32),
            });
            // First half: soft/streak alive indices; second half: solid (leaf/chunk) alive indices.
            _aliveList = device.CreateBuffer(new BufferDescriptor
            {
                Label = "Particle Alive List",
                Usage = BufferUsage.Storage | BufferUsage.CopyDst,
                Size = (u64)(2 * capacity) * sizeof(u32),
            });
        }
        else if (forceReset && _particles is not null)
        {
            using var clearEnc = device.CreateCommandEncoder(new CommandEncoderDescriptor { Label = "Particle Pool Reset" });
            clearEnc.ClearBuffer(_particles, 0, (u64)_capacity * (u64)Unsafe.SizeOf<Particle>());
            clearEnc.FinishAndSubmit(queue);
        }

        var deadIndices = new u32[_capacity];
        for (u32 i = 0; i < _capacity; i++) deadIndices[i] = i;
        queue.WriteBuffer(_deadList!, 0, (ReadOnlySpan<u32>)deadIndices);

        ReadOnlySpan<u32> initCounters = [6u, 0u, 0u, 0u, _capacity, 0u, 0u, 0u, 6u, 0u, 0u, 0u];
        queue.WriteBuffer(_counters, 0, initCounters);
        ClearResolvedLights(queue);
        _subRequestParity = 0;
        _hadSimulated = false;
    }

    /// <summary>Runs emission, compute simulation, and 3-tier GPU particle light clustering for this frame.</summary>
    public void Simulate(CommandEncoder commands, Queue queue, ParticleSystem system, f32 deltaTime, f32 totalTime,
        in CameraView view, Sun sun, ForwardPlusPipeline lighting, SunShadowPipeline shadows, SkyPipeline sky,
        FogPipeline fog, PassTimestampWrites? timestamps)
    {
        HasActiveLight = false;
        if (!system.Enabled)
        {
            HasResolvedLights = false;
            system.ClearFrameQueues();
            return;
        }

        // The pool and the types on the GPU are those of the world shown last.
        var switched = !ReferenceEquals(_simulated, system);
        _simulated = system;
        var reset = system.ConsumeResetRequested() | switched;
        EnsurePool(queue, system.MaxParticles, reset);

        if (system.ConsumeTypesDirty(out var gpuTypes) | switched)
            _typesBuffer.QueuedWrite(gpuTypes, queue);

        if (!_gBuffer.TryGetForwardPassViews(out _, out _, out _, out var depthTarget))
        {
            system.ClearFrameQueues();
            return;
        }

        var totalThreads = system.CollectFrameWork(deltaTime, out var batches, out var stirs);
        var batchesBytes = Math.Max((u64)batches.Length * (u64)Unsafe.SizeOf<ParticleEmitBatch>(),
            (u64)Unsafe.SizeOf<ParticleEmitBatch>());
        var batchesBuf = _batchesBuffer.Ensure(batchesBytes);
        if (batches.Length > 0) queue.WriteBuffer(batchesBuf, 0, batches);

        var stirsBytes = Math.Max((u64)stirs.Length * (u64)Unsafe.SizeOf<ParticleStirImpulse>(),
            (u64)Unsafe.SizeOf<ParticleStirImpulse>());
        var stirsBuf = _stirsBuffer.Ensure(stirsBytes);
        if (stirs.Length > 0) queue.WriteBuffer(stirsBuf, 0, stirs);

        var frameSeed = unchecked(++_frameCounter * 747796405u + 2891336453u);
        var readParity = _subRequestParity;
        var writeParity = 1u - readParity;
        var readCountIdx = 5u + readParity;
        var writeCountIdx = 5u + writeParity;

        var device = _loader.Gpu.Device;
        var emitBatchKey = (_particles!, _deadList!, batchesBuf, batchesBuf.GetSize());
        if (_emitBatchGroup is null || _emitBatchKey != emitBatchKey)
        {
            if (_emitBatchGroup is not null) _loader.Retire(_emitBatchGroup);
            _emitBatchGroup = _shaders.Emit.CreateBindGroup0(device, _emitLayout,
                _emitBatchUniforms.Buffer, _particles!, _deadList!, _counters, _typesBuffer.Buffer, batchesBuf, _requests,
                ubOffset: _emitBatchUniforms.OffsetBytes, ubSize: _emitBatchUniforms.Size,
                typesOffset: _typesBuffer.OffsetBytes, typesSize: _typesBuffer.Size);
            _emitBatchKey = emitBatchKey;
        }

        var emitSubKey = (_particles!, _deadList!, batchesBuf, batchesBuf.GetSize());
        if (_emitSubGroup is null || _emitSubKey != emitSubKey)
        {
            if (_emitSubGroup is not null) _loader.Retire(_emitSubGroup);
            _emitSubGroup = _shaders.Emit.CreateBindGroup0(device, _emitLayout,
                _emitSubUniforms.Buffer, _particles!, _deadList!, _counters, _typesBuffer.Buffer, batchesBuf, _requests,
                ubOffset: _emitSubUniforms.OffsetBytes, ubSize: _emitSubUniforms.Size,
                typesOffset: _typesBuffer.OffsetBytes, typesSize: _typesBuffer.Size);
            _emitSubKey = emitSubKey;
        }

        var simPoolKey = (_particles!, _deadList!, _aliveList!, stirsBuf, stirsBuf.GetSize());
        if (_simPoolGroup is null || _simPoolKey != simPoolKey)
        {
            if (_simPoolGroup is not null) _loader.Retire(_simPoolGroup);
            _simPoolGroup = _shaders.Simulate.CreateBindGroup0(device, _simPoolLayout,
                _simUniforms.Buffer, _particles!, _deadList!, _aliveList!, _counters, _typesBuffer.Buffer, _requests,
                stirsBuf,
                ubOffset: _simUniforms.OffsetBytes, ubSize: _simUniforms.Size,
                typesOffset: _typesBuffer.OffsetBytes, typesSize: _typesBuffer.Size);
            _simPoolKey = simPoolKey;
        }

        var (lights, lightsSize) = lighting.Lights;
        var sceneBuf = lighting.SceneUniforms;
        var shadowBuf = shadows.ReceiverUniforms;
        var fogBuf = fog.Uniforms;
        var clusterBuf = lighting.ClusterLights;
        var simSceneKey = new SimSceneKey(
            sceneBuf.Buffer, sceneBuf.OffsetBytes, sceneBuf.Size,
            depthTarget.DepthOnlyView,
            lights, lightsSize,
            clusterBuf, clusterBuf.GetSize(),
            shadowBuf.Buffer, shadowBuf.OffsetBytes, shadowBuf.Size,
            shadows.MapView, shadows.ShadowSampler,
            shadows.GlassMapView, shadows.GlassSampler,
            sky.Diffuse,
            fogBuf.Buffer, fogBuf.OffsetBytes, fogBuf.Size,
            fog.View, sky.Sampler);
        if (_simSceneGroup is null || _simSceneKey != simSceneKey)
        {
            if (_simSceneGroup is not null) _loader.Retire(_simSceneGroup);
            _simSceneGroup = _shaders.Simulate.CreateBindGroup1(device, _simSceneLayout,
                sceneBuf.Buffer, depthTarget.DepthOnlyView, lights, clusterBuf,
                shadowBuf.Buffer, shadows.MapView, shadows.ShadowSampler, shadows.GlassMapView, shadows.GlassSampler,
                sky.Diffuse, fogBuf.Buffer, fog.View, sky.Sampler,
                ubSceneOffset: sceneBuf.OffsetBytes, ubSceneSize: sceneBuf.Size,
                lightsBufferSize: lightsSize,
                ubShadowOffset: shadowBuf.OffsetBytes, ubShadowSize: shadowBuf.Size,
                ubFogOffset: fogBuf.OffsetBytes, ubFogSize: fogBuf.Size);
            _simSceneKey = simSceneKey;
        }

        if (totalThreads > 0)
        {
            var emitBatchU = new ParticleEmitUniforms
            {
                Mode = 0,
                BatchCount = (u32)batches.Length,
                TotalThreads = totalThreads,
                MaxParticles = _capacity,
                RequestReadOffset = readParity * MaxRequests,
                RequestCountIndex = readCountIdx,
                MaxRequests = MaxRequests,
                FrameSeed = frameSeed,
            };
            queue.WriteBuffer(_emitBatchUniforms.Buffer, _emitBatchUniforms.OffsetBytes,
                new ReadOnlySpan<ParticleEmitUniforms>(ref emitBatchU));
        }

        if (_hadSimulated && !system.Paused)
        {
            var emitSubU = new ParticleEmitUniforms
            {
                Mode = 1,
                BatchCount = 0,
                TotalThreads = MaxRequests * MaxSubCount,
                MaxParticles = _capacity,
                RequestReadOffset = readParity * MaxRequests,
                RequestCountIndex = readCountIdx,
                MaxRequests = MaxRequests,
                FrameSeed = frameSeed ^ 0xA5A5A5A5u,
            };
            queue.WriteBuffer(_emitSubUniforms.Buffer, _emitSubUniforms.OffsetBytes,
                new ReadOnlySpan<ParticleEmitUniforms>(ref emitSubU));
        }

        Matrix4x4.Invert(view.ViewProjectionMatrix, out var invVp);
        var dt = system.Paused ? 0f : Math.Clamp(deltaTime, 0f, 0.1f) * Math.Max(system.TimeScale, 0f);
        var camRight = new Vector3(view.ViewMatrix.M11, view.ViewMatrix.M21, view.ViewMatrix.M31);
        var camUp = new Vector3(view.ViewMatrix.M12, view.ViewMatrix.M22, view.ViewMatrix.M32);
        u32 simFlags = (system.Collision ? 1u : 0u) | 2u; // bit 1 = valid depth
        var simU = new ParticleSimUniforms
        {
            ViewProjectionRef = view.ViewProjectionMatrix,
            InvViewProjectionRef = invVp,
            Gravity = new vec3(system.Gravity.X, system.Gravity.Y, system.Gravity.Z),
            DeltaTime = dt,
            Wind = new vec3(system.Wind.X, system.Wind.Y, system.Wind.Z),
            Time = totalTime,
            CameraRight = new vec3(camRight.X, camRight.Y, camRight.Z),
            MaxParticles = _capacity,
            CameraUp = new vec3(camUp.X, camUp.Y, camUp.Z),
            Flags = simFlags,
            ToSun = new vec3(sun.ToSun.X, sun.ToSun.Y, sun.ToSun.Z),
            DepthScale = view.ProjectionMatrix.M43,
            SunColor = new vec3(sun.Color.X, sun.Color.Y, sun.Color.Z),
            DepthOffset = view.ProjectionMatrix.M33,
            DepthWidth = depthTarget.Tex.GetWidth(),
            DepthHeight = depthTarget.Tex.GetHeight(),
            RequestWriteOffset = writeParity * MaxRequests,
            MaxRequests = MaxRequests,
            StirCount = (u32)stirs.Length,
            RequestCountWriteIndex = writeCountIdx,
            FrameSeed = frameSeed,
        };
        queue.WriteBuffer(_simUniforms.Buffer, _simUniforms.OffsetBytes,
            new ReadOnlySpan<ParticleSimUniforms>(ref simU));

        // Reset soft alive count (slot 1), solid alive count (slot 9), and next sub-spawn request count.
        commands.ClearBuffer(_counters, sizeof(u32), sizeof(u32));
        commands.ClearBuffer(_counters, 9 * sizeof(u32), sizeof(u32));
        commands.ClearBuffer(_counters, (u64)writeCountIdx * sizeof(u32), sizeof(u32));

        using (var pass = commands.BeginComputePass(new ComputePassDescriptor
               {
                   Label = "Particles: Simulate",
                   TimestampWrites = timestamps,
               }))
        {
            if (totalThreads > 0)
            {
                pass.SetPipeline(_emitPipeline);
                pass.SetBindGroup(0, _emitBatchGroup);
                pass.DispatchWorkgroups((totalThreads + WorkgroupSize - 1) / WorkgroupSize, 1, 1);
            }

            if (_hadSimulated && !system.Paused)
            {
                pass.SetPipeline(_emitPipeline);
                pass.SetBindGroup(0, _emitSubGroup);
                pass.DispatchWorkgroups((MaxRequests * MaxSubCount + WorkgroupSize - 1) / WorkgroupSize, 1, 1);
            }

            pass.SetPipeline(_simPipeline);
            pass.SetBindGroup(0, _simPoolGroup);
            pass.SetBindGroup(1, _simSceneGroup);
            pass.DispatchWorkgroups((_capacity + WorkgroupSize - 1) / WorkgroupSize, 1, 1);
        }

        if (system.ParticleLights)
        {
            UpdateParticleLights(commands, queue, view.Position, dt);
        }
        else if (HasResolvedLights)
        {
            ClearResolvedLights(queue);
        }

        _subRequestParity = writeParity;
        _hadSimulated = true;
        system.ClearFrameQueues();
    }

    private void UpdateParticleLights(CommandEncoder commands, Queue queue, Vector3 cameraPos, f32 dt)
    {
        var accumKey = (_particles!, _aliveList!);
        if (_lightAccumGroup is null || _lightAccumKey != accumKey)
        {
            if (_lightAccumGroup is not null) _loader.Retire(_lightAccumGroup);
            _lightAccumGroup = _shaders.LightAccum.CreateBindGroup0(_loader.Gpu.Device, _lightAccumLayout,
                _lightUniforms.Buffer, _particles!, _aliveList!, _counters, _typesBuffer.Buffer, _lightCells,
                ubOffset: _lightUniforms.OffsetBytes, ubSize: _lightUniforms.Size,
                typesOffset: _typesBuffer.OffsetBytes, typesSize: _typesBuffer.Size);
            _lightAccumKey = accumKey;
        }

        var t0Origin = SnapOrigin(cameraPos, 1.5f, 4f, 3f, 4f);
        var t1Origin = SnapOrigin(cameraPos, 4.5f, 4f, 2f, 4f);
        var t2Origin = SnapOrigin(cameraPos, 13.5f, 4f, 2f, 4f);
        var smoothAlpha = !HasResolvedLights || dt <= 0f ? 1f : 1f - MathF.Exp(-dt * 12f);
        var fadeFactor = dt <= 0f ? 1f : MathF.Exp(-dt * 10f);
        var lightU = new ParticleLightUniforms(
            new vec4(t0Origin.X, t0Origin.Y, t0Origin.Z, 1.5f),
            new vec4(t1Origin.X, t1Origin.Y, t1Origin.Z, 4.5f),
            new vec4(t2Origin.X, t2Origin.Y, t2Origin.Z, 13.5f),
            new vec3(cameraPos.X, cameraPos.Y, cameraPos.Z),
            smoothAlpha,
            _capacity,
            MaxParticleLights,
            fadeFactor,
            0u);
        queue.WriteBuffer(_lightUniforms.Buffer, _lightUniforms.OffsetBytes,
            new ReadOnlySpan<ParticleLightUniforms>(ref lightU));

        var nextParity = 1 - _lightParity;
        commands.ClearBuffer(_lightCells, 0, LightCellsSize);
        commands.ClearBuffer(_lightCounters, 0, LightCountersSize);

        // Separate compute passes guarantee WebGPU storage barrier between Accum -> Build -> Resolve.
        using (var pass = commands.BeginComputePass(new ComputePassDescriptor { Label = "Particles: Light Accum" }))
        {
            pass.SetPipeline(_lightAccumPipeline);
            pass.SetBindGroup(0, _lightAccumGroup);
            pass.DispatchWorkgroups((_capacity + WorkgroupSize - 1) / WorkgroupSize, 1, 1);
        }

        const u32 cellGroups = (LightCellCount + WorkgroupSize - 1) / WorkgroupSize;
        using (var pass = commands.BeginComputePass(new ComputePassDescriptor { Label = "Particles: Light Build" }))
        {
            pass.SetPipeline(_lightBuildPipeline);
            pass.SetBindGroup(0, _lightBuildGroups[nextParity]);
            pass.DispatchWorkgroups(cellGroups, 1, 1);
        }

        using (var pass = commands.BeginComputePass(new ComputePassDescriptor { Label = "Particles: Light Resolve" }))
        {
            pass.SetPipeline(_lightResolvePipeline);
            pass.SetBindGroup(0, _lightResolveGroups[nextParity]);
            pass.DispatchWorkgroups(cellGroups, 1, 1);
        }

        _lightParity = nextParity;
        HasResolvedLights = true;

        static Vector3 SnapOrigin(Vector3 pos, f32 cellSize, f32 halfX, f32 halfY, f32 halfZ) => new(
            (MathF.Floor(pos.X / cellSize) - halfX) * cellSize,
            (MathF.Floor(pos.Y / cellSize) - halfY) * cellSize,
            (MathF.Floor(pos.Z / cellSize) - halfZ) * cellSize);
    }

    /// <summary>
    /// Draws solid cutout particles (leaves, debris chunks) with depth writes into the lit scene target. Run before
    /// transparent meshes on Forward+/VisibilityBuffer, and after <c>ApplyDeferredLighting</c> on Deferred.
    /// </summary>
    public void DrawSolid(CommandEncoder commands, ParticleSystem system, PassTimestampWrites? timestamps = null)
    {
        if (!system.Enabled || !_hadSimulated || _particles is null || _aliveList is null) return;
        if (!_gBuffer.TryGetForwardPassViews(out var emissive, out _, out _, out var depth)) return;

        var solidKey = (_particles, _aliveList);
        if (_solidGroup is null || _solidKey != solidKey)
        {
            if (_solidGroup is not null) _loader.Retire(_solidGroup);
            _solidGroup = _shaders.Solid.CreateBindGroup0(_loader.Gpu.Device, _solidLayout,
                _simUniforms.Buffer, _particles, _aliveList, _typesBuffer.Buffer,
                ubOffset: _simUniforms.OffsetBytes, ubSize: _simUniforms.Size,
                typesOffset: _typesBuffer.OffsetBytes, typesSize: _typesBuffer.Size);
            _solidKey = solidKey;
        }

        using var solidPass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "Particles: Solid",
            TimestampWrites = timestamps,
            ColorAttachments =
            [
                new RenderPassColorAttachment { View = emissive.View, LoadOp = LoadOp.Load, StoreOp = StoreOp.Store },
            ],
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = depth.View, DepthLoadOp = LoadOp.Load, DepthStoreOp = StoreOp.Store, StencilReadOnly = true,
            },
        });
        solidPass.SetPipeline(_solidPipeline);
        solidPass.SetBindGroup(0, _solidGroup);
        solidPass.DrawIndirect(_counters, 8 * sizeof(u32));
    }

    /// <summary>
    /// Draws soft/emissive particles into WBOIT accum/reveal (Load) and the additive HDR particle light target (Clear).
    /// </summary>
    public void DrawTransparent(CommandEncoder commands, ParticleSystem system, u32 width, u32 height,
        PassTimestampWrites? timestamps)
    {
        if (!system.Enabled || !_hadSimulated || _particles is null || _aliveList is null) return;
        if (!_gBuffer.TryGetAlphaBlendViews(out _, out var accum, out var reveal, out var depth)) return;

        _particleLight.EnsureSize(width, height);
        if (!_particleLight.TryGetTargets(out var lightTarget)) return;

        var renderKey = (_particles, _aliveList, depth.DepthOnlyView);
        if (_renderGroup is null || _renderKey != renderKey)
        {
            if (_renderGroup is not null) _loader.Retire(_renderGroup);
            _renderGroup = _shaders.Render.CreateBindGroup0(_loader.Gpu.Device, _renderLayout,
                _simUniforms.Buffer, _particles, _aliveList, _typesBuffer.Buffer, depth.DepthOnlyView,
                ubOffset: _simUniforms.OffsetBytes, ubSize: _simUniforms.Size,
                typesOffset: _typesBuffer.OffsetBytes, typesSize: _typesBuffer.Size);
            _renderKey = renderKey;
        }

        using var pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "Particles: Draw",
            TimestampWrites = timestamps,
            ColorAttachments =
            [
                new RenderPassColorAttachment { View = accum.View, LoadOp = LoadOp.Load, StoreOp = StoreOp.Store },
                new RenderPassColorAttachment { View = reveal.View, LoadOp = LoadOp.Load, StoreOp = StoreOp.Store },
                new RenderPassColorAttachment
                {
                    View = lightTarget.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store,
                    ClearValue = new Color(0, 0, 0, 0),
                },
            ],
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = depth.View, DepthReadOnly = true, StencilReadOnly = true,
            },
        });
        pass.SetPipeline(_renderPipeline);
        pass.SetBindGroup(0, _renderGroup);
        pass.DrawIndirect(_counters, 0);
        HasActiveLight = true;
    }

    /// <summary>Reads particle pool and active light counts back asynchronously without stalling the frame.</summary>
    public void ReadStats(Queue queue, ParticleSystem system)
    {
        if (!system.ReadStats || !system.Enabled || _particles is null) return;
        if (_readingLightStats is { } lightReading)
        {
            if (lightReading.IsCompleted)
            {
                _readingLightStats = null;
                if (lightReading.Result == MapAsyncStatus.Success)
                {
                    _lightCountersReadback.GetConstMappedRange<u32>(0, LightCounterCount, counters =>
                        _latestActiveLights = Math.Min(counters[1], MaxParticleLights));
                    _lightCountersReadback.Unmap();
                }
            }
        }

        if (_readingStats is { } reading)
        {
            if (!reading.IsCompleted) return;
            _readingStats = null;
            if (reading.Result == MapAsyncStatus.Success)
            {
                _readback.GetConstMappedRange<u32>(0, CounterCount, counters =>
                    system.LatestStats = new ParticleStats(counters[1] + counters[9], counters[4], _capacity,
                        HasResolvedLights ? _latestActiveLights : 0u));
                _readback.Unmap();
            }
        }

        using (var commands = _loader.Gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor
               { Label = "Particle Stats Readback" }))
        {
            commands.CopyBufferToBuffer(_counters, 0, _readback, 0, CountersSize);
            if (_readingLightStats is null)
                commands.CopyBufferToBuffer(_lightCounters, 0, _lightCountersReadback, 0, LightCountersSize);
            commands.FinishAndSubmit(queue);
        }

        _readingStats = _readback.MapAsync(MapMode.Read);
        _readingLightStats ??= _lightCountersReadback.MapAsync(MapMode.Read);
    }

    public bool IsUpToDate(ParticleShaders shaders) => _shaders == shaders;

    private void ReleasePool()
    {
        if (_emitBatchGroup is not null) _loader.Retire(_emitBatchGroup);
        if (_emitSubGroup is not null) _loader.Retire(_emitSubGroup);
        if (_simPoolGroup is not null) _loader.Retire(_simPoolGroup);
        if (_lightAccumGroup is not null) _loader.Retire(_lightAccumGroup);
        if (_solidGroup is not null) _loader.Retire(_solidGroup);
        if (_renderGroup is not null) _loader.Retire(_renderGroup);
        (_emitBatchGroup, _emitSubGroup, _simPoolGroup, _lightAccumGroup, _solidGroup, _renderGroup) =
            (null, null, null, null, null, null);
        (_emitBatchKey, _emitSubKey, _simPoolKey, _lightAccumKey, _solidKey, _renderKey) =
            (null, null, null, null, null, null);

        if (_particles is not null) _loader.Retire(_particles);
        if (_deadList is not null) _loader.Retire(_deadList);
        if (_aliveList is not null) _loader.Retire(_aliveList);
        (_particles, _deadList, _aliveList) = (null, null, null);
    }

    public void Dispose()
    {
        ReleasePool();
        if (_simSceneGroup is not null) _loader.Retire(_simSceneGroup);
        _simSceneKey = null;
        foreach (var group in _lightBuildGroups) _loader.Retire(group);
        foreach (var group in _lightResolveGroups) _loader.Retire(group);
        foreach (var group in _lightShadowGroups)
            if (group is not null) _loader.Retire(group);
        _loader.Retire(_emitPipeline);
        _loader.Retire(_simPipeline);
        _loader.Retire(_lightAccumPipeline);
        _loader.Retire(_lightBuildPipeline);
        _loader.Retire(_lightResolvePipeline);
        _loader.Retire(_lightShadowPipeline);
        _loader.Retire(_solidPipeline);
        _loader.Retire(_renderPipeline);
        _loader.Retire(_emitLayout);
        _loader.Retire(_simPoolLayout);
        _loader.Retire(_simSceneLayout);
        _loader.Retire(_lightAccumLayout);
        _loader.Retire(_lightBuildLayout);
        _loader.Retire(_lightResolveLayout);
        _loader.Retire(_lightShadowLayout);
        _loader.Retire(_solidLayout);
        _loader.Retire(_renderLayout);
        _loader.Retire(_counters);
        _loader.Retire(_readback);
        _loader.Retire(_requests);
        _loader.Retire(_lightCells);
        _loader.Retire(_lightCandidates);
        _loader.Retire(_lightCounters);
        _loader.Retire(_lightCountersReadback);
        foreach (var buf in _resolvedLights) _loader.Retire(buf);
        _loader.Retire(_fallbackLightView);
        _loader.Retire(_fallbackLight);
        _particleLight.Release();
        _emitBatchUniforms.Dispose();
        _emitSubUniforms.Dispose();
        _simUniforms.Dispose();
        _lightUniforms.Dispose();
        _lightShadowUniforms.Dispose();
        _lightSources.Dispose();
        _typesBuffer.Dispose();
        _batchesBuffer.Dispose();
        _stirsBuffer.Dispose();
    }
}
