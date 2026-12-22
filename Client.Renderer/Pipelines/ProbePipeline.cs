using System.Numerics;
using System.Runtime.InteropServices;
using Client.Renderer.Culling;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Profiling;
using Client.Renderer.Resources;
using Client.Renderer.Shadows;
using Client.WebGpu;
using Client.Wgsl;
using Common.Assets;
using GlmSharp;
using Interception;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Client.Renderer.Pipelines;

internal readonly record struct ProbeShaders(
    IProbeSkyShader Sky,
    IProbeCaptureShader Capture,
    ICubeDownsampleShader Downsample,
    IProbePrefilterShader Prefilter,
    IProbeIrradianceShader Irradiance)
{
    public static ProbeShaders From(IShaderManager shaders) => new(
        shaders.GetCurrentShader<IProbeSkyShader>(),
        shaders.GetCurrentShader<IProbeCaptureShader>(),
        shaders.GetCurrentShader<ICubeDownsampleShader>(),
        shaders.GetCurrentShader<IProbePrefilterShader>(),
        shaders.GetCurrentShader<IProbeIrradianceShader>());
}

/// <summary>
/// Captures, prefilters, and projects local room reflection and irradiance probes (<see cref="LevelProbe"/>) on the GPU.
/// Each probe captures static geometry plus the open sky into a scratch cube map, generates mips, GGX-prefilters into
/// a shared <c>texture_cube_array</c>, and writes 9-band SH coefficients directly into <see cref="ProbesBuffer"/>.
/// In steady state, capture cost is zero; lit shaders sample the cube array with box-projected parallax correction.
/// </summary>
[ExcludeFromInterception]
internal sealed class ProbePipeline : IDisposable
{
    public const i32 MaxProbes = 16;

    public const u32 CaptureSize = 128;
    private const u32 CaptureLevels = 6;
    private const u32 ReflectionSize = 128, ReflectionLevels = 6; // Matches SkyPipeline.ReflectionLevels (lastSkyLevel = 5)
    private const u32 WorkgroupSize = 8;
    private const f32 CaptureNear = 0.1f;

    /// <summary>How far from a probe there is something in it, along each axis.</summary>
    public const f32 CaptureFar = 160f;

    private const TextureFormat Format = TextureFormat.RGBA16Float;
    private const TextureFormat DepthFormat = TextureFormat.Depth32Float;
    private static readonly u64 HeaderBytes = 16;
    private static readonly u64 ProbeStride = (u64)Marshal.SizeOf<ProbeData>();
    private static readonly u64 ProbesBufferBytes = HeaderBytes + (u64)MaxProbes * ProbeStride;

    private readonly ResourceManager _loader;
    private readonly ProbeShaders _shaders;
    private readonly PbrPipeline _materials;
    private readonly MeshletPipeline _meshlets;

    private readonly BindGroupLayout _skyLayout, _captureLayout, _downsampleLayout, _prefilterLayout, _irradianceLayout;
    private readonly ComputePipeline _skyPipeline, _downsamplePipeline, _prefilterPipeline, _irradiancePipeline;
    private readonly RenderPipeline _capturePipeline, _captureDoubleSidedPipeline;
    private readonly Func<MeshletBucket, RenderPipeline> _capturePipelineFor;

    private readonly Texture _reflectionArray, _scratchCube, _scratchDepth;
    private readonly TextureView _scratchCubeView, _scratchDepthView;
    private readonly TextureView[] _scratchFaceTargets = new TextureView[CubeFaces.Count];
    private readonly TextureView[] _scratchMipArrays = new TextureView[CaptureLevels];
    private readonly TextureView[,] _arrayMipTargets = new TextureView[MaxProbes, ReflectionLevels];

    private readonly MeshletView _probeView;
    private readonly GpuScratchBuffer _probeLights;
    private readonly AjivaBuffer<ProbeCaptureUniform>[] _faceUniforms = new AjivaBuffer<ProbeCaptureUniform>[CubeFaces.Count];
    private readonly AjivaBuffer<ProbePrefilterUniform>[] _prefilterUniforms = new AjivaBuffer<ProbePrefilterUniform>[ReflectionLevels];
    private readonly AjivaBuffer<ProbeIrradianceUniform> _irradianceUniform;
    private readonly BindGroup[] _downsampleGroups = new BindGroup[CaptureLevels - 1];

    private readonly List<LevelProbe> _probes = [];
    private i32 _capturedCount;
    private readonly StaticDraws _staticDraws = new(shaded: true);
    private (Vector3 ToSun, Vector3 Sunlight)? _skySignature;

    /// <summary>See <see cref="MeshDetail"/>; used from the next capture on.</summary>
    public f32 TexelError { get; set; }

    public ProbePipeline(ResourceManager loader, ProbeShaders shaders, PbrPipeline materials, MeshletPipeline meshlets)
    {
        _loader = loader;
        _shaders = shaders;
        _materials = materials;
        _meshlets = meshlets;
        var device = loader.Gpu.Device;

        (_skyLayout, _skyPipeline) = CreateCompute("Probe: sky", shaders.Sky.CreateBindGroupLayout0(device),
            shaders.Sky.CreatePipelineLayout, shaders.Sky.CreateShaderModule(device), shaders.Sky.ComputeEntryPoint);
        (_downsampleLayout, _downsamplePipeline) = CreateCompute("Probe: downsample",
            shaders.Downsample.CreateBindGroupLayout0(device), shaders.Downsample.CreatePipelineLayout,
            shaders.Downsample.CreateShaderModule(device), shaders.Downsample.ComputeEntryPoint);
        (_prefilterLayout, _prefilterPipeline) = CreateCompute("Probe: prefilter",
            shaders.Prefilter.CreateBindGroupLayout0(device), shaders.Prefilter.CreatePipelineLayout,
            shaders.Prefilter.CreateShaderModule(device), shaders.Prefilter.ComputeEntryPoint);
        (_irradianceLayout, _irradiancePipeline) = CreateCompute("Probe: irradiance",
            shaders.Irradiance.CreateBindGroupLayout0(device, probesMinSize: 0), shaders.Irradiance.CreatePipelineLayout,
            shaders.Irradiance.CreateShaderModule(device), shaders.Irradiance.ComputeEntryPoint);

        _captureLayout = shaders.Capture.CreateBindGroupLayout0(device, lightsBufferMinSize: 0);
        using (var pipelineLayout = shaders.Capture.CreatePipelineLayout(device, _captureLayout,
                   materials.SceneDataLayout, materials.TextureLayout))
        using (var module = shaders.Capture.CreateShaderModule(device))
        {
            _capturePipeline = CreateCapture("ProbeCapture", CullMode.Back);
            _captureDoubleSidedPipeline = CreateCapture("ProbeCapture_DoubleSided", CullMode.None);

            RenderPipeline CreateCapture(string label, CullMode cull) => device.CreateRenderPipelineSync(new RenderPipelineDescriptor
            {
                Label = label,
                Layout = pipelineLayout,
                Vertex = new VertexState { Module = module, EntryPoint = shaders.Capture.VertexEntryPoint },
                Primitive = new PrimitiveState
                {
                    Topology = PrimitiveTopology.TriangleList,
                    // CubeFaces views are mirrored to match cubemap layout, so front faces wind CW.
                    FrontFace = FrontFace.CW,
                    CullMode = cull,
                },
                DepthStencil = new DepthStencilState
                {
                    Format = DepthFormat,
                    DepthCompare = CompareFunction.GreaterEqual,
                    DepthWriteEnabled = OptionalBool.True,
                    StencilFront = new StencilFaceState { Compare = CompareFunction.Always },
                    StencilBack = new StencilFaceState { Compare = CompareFunction.Always },
                },
                Fragment = new FragmentState
                {
                    Module = module,
                    EntryPoint = shaders.Capture.FragmentEntryPoint,
                    Targets = [new ColorTargetState { Format = Format, WriteMask = ColorWriteMask.All }],
                },
            });
        }

        _capturePipelineFor = bucket => bucket.DoubleSided ? _captureDoubleSidedPipeline : _capturePipeline;

        _reflectionArray = device.CreateTexture(new TextureDescriptor
        {
            Label = "Probe Reflections",
            Usage = TextureUsage.TextureBinding | TextureUsage.StorageBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(ReflectionSize, ReflectionSize, (u32)(MaxProbes * CubeFaces.Count)),
            Format = Format,
            MipLevelCount = ReflectionLevels,
            SampleCount = 1,
        });
        ReflectionArrayView = _reflectionArray.CreateView(new TextureViewDescriptor
        {
            Label = "Probe Reflections CubeArray",
            Format = Format,
            Dimension = TextureViewDimension.CubeArray,
            Aspect = TextureAspect.All,
            BaseMipLevel = 0,
            MipLevelCount = ReflectionLevels,
            BaseArrayLayer = 0,
            ArrayLayerCount = (u32)(MaxProbes * CubeFaces.Count),
        });

        for (var p = 0; p < MaxProbes; p++)
        {
            for (var m = 0u; m < ReflectionLevels; m++)
            {
                _arrayMipTargets[p, m] = _reflectionArray.CreateView(new TextureViewDescriptor
                {
                    Format = Format,
                    Dimension = TextureViewDimension.D2Array,
                    Aspect = TextureAspect.All,
                    BaseMipLevel = m,
                    MipLevelCount = 1,
                    BaseArrayLayer = (u32)(p * CubeFaces.Count),
                    ArrayLayerCount = CubeFaces.Count,
                });
            }
        }

        _scratchCube = device.CreateTexture(new TextureDescriptor
        {
            Label = "Probe Capture Scratch",
            Usage = TextureUsage.TextureBinding | TextureUsage.StorageBinding | TextureUsage.RenderAttachment,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(CaptureSize, CaptureSize, CubeFaces.Count),
            Format = Format,
            MipLevelCount = CaptureLevels,
            SampleCount = 1,
        });
        _scratchCubeView = _scratchCube.CreateView(new TextureViewDescriptor
        {
            Format = Format,
            Dimension = TextureViewDimension.Cube,
            Aspect = TextureAspect.All,
            BaseMipLevel = 0,
            MipLevelCount = CaptureLevels,
            BaseArrayLayer = 0,
            ArrayLayerCount = CubeFaces.Count,
        });
        for (var f = 0u; f < CubeFaces.Count; f++)
        {
            _scratchFaceTargets[f] = _scratchCube.CreateView(new TextureViewDescriptor
            {
                Format = Format,
                Dimension = TextureViewDimension.D2,
                Aspect = TextureAspect.All,
                BaseMipLevel = 0,
                MipLevelCount = 1,
                BaseArrayLayer = f,
                ArrayLayerCount = 1,
            });
        }

        for (var m = 0u; m < CaptureLevels; m++)
        {
            _scratchMipArrays[m] = _scratchCube.CreateView(new TextureViewDescriptor
            {
                Format = Format,
                Dimension = TextureViewDimension.D2Array,
                Aspect = TextureAspect.All,
                BaseMipLevel = m,
                MipLevelCount = 1,
                BaseArrayLayer = 0,
                ArrayLayerCount = CubeFaces.Count,
            });
        }

        _scratchDepth = device.CreateTexture(new TextureDescriptor
        {
            Label = "Probe Capture Depth",
            Usage = TextureUsage.RenderAttachment,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(CaptureSize, CaptureSize, 1),
            Format = DepthFormat,
            MipLevelCount = 1,
            SampleCount = 1,
        });
        _scratchDepthView = _scratchDepth.CreateView();

        ProbesBuffer = device.CreateBuffer(new BufferDescriptor
        {
            Label = "ProbesBuffer",
            Usage = BufferUsage.Storage | BufferUsage.CopyDst,
            Size = ProbesBufferBytes,
        });
        ProbesBufferSize = ProbesBufferBytes;

        _probeView = new MeshletView(loader, "Probe");
        _probeLights = new GpuScratchBuffer(loader, "Probe Lights", BufferUsage.Storage | BufferUsage.CopyDst);
        for (var f = 0; f < CubeFaces.Count; f++)
            _faceUniforms[f] = loader.CreateBuffer<ProbeCaptureUniform>(
                BufferUsage.Uniform | BufferUsage.CopyDst, 1, $"ProbeCaptureUniform.{f}");

        var sharpLevel = MathF.Log2(CaptureSize / (f32)ReflectionSize);
        for (var m = 0u; m < ReflectionLevels; m++)
        {
            _prefilterUniforms[m] = loader.CreateBuffer<ProbePrefilterUniform>(
                BufferUsage.Uniform | BufferUsage.CopyDst, 1, $"ProbePrefilterUniform.{m}");
            var pf = new ProbePrefilterUniform
            {
                Roughness = m / (f32)(ReflectionLevels - 1),
                SourceSize = CaptureSize,
                SharpLevel = sharpLevel,
            };
            loader.Gpu.Queue.WriteBuffer(_prefilterUniforms[m].Buffer, _prefilterUniforms[m].OffsetBytes,
                new ReadOnlySpan<ProbePrefilterUniform>(ref pf));
        }

        _irradianceUniform = loader.CreateBuffer<ProbeIrradianceUniform>(
            BufferUsage.Uniform | BufferUsage.CopyDst, 1, "ProbeIrradianceUniform");

        for (var m = 0; m < _downsampleGroups.Length; m++)
            _downsampleGroups[m] = shaders.Downsample.CreateBindGroup0(device, _downsampleLayout,
                _scratchMipArrays[m], _scratchMipArrays[m + 1]);

        WriteHeader(loader.Gpu.Queue, 0);

        (BindGroupLayout, ComputePipeline) CreateCompute(string label, BindGroupLayout layout,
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
    }

    public Buffer ProbesBuffer { get; }
    public u64 ProbesBufferSize { get; }
    public TextureView ReflectionArrayView { get; }

    /// <summary>Probes still waiting to be captured (used by headless shots to wait for convergence).</summary>
    public i32 Waiting => Math.Max(0, _probes.Count - _capturedCount);

    public i32 ActiveCount => _capturedCount;

    /// <summary>The probes still to be captured.</summary>
    public ReadOnlySpan<LevelProbe> Uncaptured => CollectionsMarshal.AsSpan(_probes)[_capturedCount..];

    /// <summary>Configures the probes for the current level, sorted by descending priority.</summary>
    public void SetProbes(Queue queue, IReadOnlyList<LevelProbe>? probes)
    {
        _probes.Clear();
        _capturedCount = 0;
        if (probes is { Count: > 0 })
        {
            foreach (var probe in probes.OrderByDescending(p => p.Priority).Take(MaxProbes))
                _probes.Add(probe);
        }

        WriteHeader(queue, 0);
        for (var i = 0; i < _probes.Count; i++)
            WriteProbeGeometry(queue, i, _probes[i]);
    }

    /// <summary>Marks all probes dirty so they recapture (e.g. after lighting changes).</summary>
    public void Invalidate() => _capturedCount = 0;

    /// <summary>
    /// Captures at most one pending probe per frame once static geometry finishes uploading.
    /// Must run after <see cref="SkyPipeline.Update"/>, <see cref="SunShadowPipeline"/>, and <see cref="LightShadowPipeline"/>.
    /// </summary>
    public void Update(
        Queue queue,
        IReadOnlyList<PbrInstancedMeshBuffer> staticDraws,
        bool drawPending,
        bool streaming,
        SceneLights sceneLights,
        Sun sun,
        SkyLight skyLight,
        Vector3 ambientColor,
        SunShadowPipeline sunShadows,
        SkyPipeline sky,
        LightShadowPipeline lightShadows,
        GpuTimer? timer)
    {
        if (_probes.Count == 0) return;

        var changed = !_staticDraws.Update(staticDraws, drawPending, out var changes) || !changes.IsEmpty;
        var sunlight = skyLight.Enabled ? Sun.ColorAboveAir * Math.Max(skyLight.Brightness, 0f) : Vector3.Zero;
        var skySig = (sun.ToSun, sunlight);
        if (changed || _skySignature != skySig)
        {
            _skySignature = skySig;
            _capturedCount = 0;
        }

        // Wait until meshes and textures finish uploading before baking room probes, unless everything is already ready.
        if (streaming) return;
        if (_capturedCount >= _probes.Count) return;

        var index = _capturedCount;
        CaptureProbe(queue, index, _probes[index], staticDraws, drawPending, sceneLights, sun, ambientColor,
            sunShadows, sky, lightShadows, timer);
        _capturedCount++;
        WriteHeader(queue, (u32)_capturedCount);
    }

    private void CaptureProbe(
        Queue queue,
        i32 index,
        LevelProbe probe,
        IReadOnlyList<PbrInstancedMeshBuffer> staticDraws,
        bool drawPending,
        SceneLights sceneLights,
        Sun sun,
        Vector3 ambientColor,
        SunShadowPipeline sunShadows,
        SkyPipeline sky,
        LightShadowPipeline lightShadows,
        GpuTimer? timer)
    {
        var device = _loader.Gpu.Device;
        var lights = sceneLights.BuildForProbe(sun, lightShadows, probe.Position, CaptureFar);
        var lightsSize = (u64)lights.Length * (u64)Marshal.SizeOf<LightData>();
        var lightsBuf = _probeLights.Ensure(lightsSize);
        queue.WriteBuffer(lightsBuf, 0, lights);

        for (var f = 0; f < CubeFaces.Count; f++)
        {
            var u = new ProbeCaptureUniform
            {
                ViewProjectionRef = CubeFaces.ViewProjection(f, probe.Position, CaptureNear, CaptureFar),
                ProbePositionRef = probe.Position,
                LightCount = (u32)lights.Length,
                AmbientColorRef = ambientColor,
            };
            queue.WriteBuffer(_faceUniforms[f].Buffer, _faceUniforms[f].OffsetBytes,
                new ReadOnlySpan<ProbeCaptureUniform>(ref u));
        }

        var irr = new ProbeIrradianceUniform { ProbeIndex = (u32)index };
        queue.WriteBuffer(_irradianceUniform.Buffer, _irradianceUniform.OffsetBytes,
            new ReadOnlySpan<ProbeIrradianceUniform>(ref irr));

        using var skyGroup = _shaders.Sky.CreateBindGroup0(device, _skyLayout, sky.View, sky.Sampler, _scratchMipArrays[0]);
        using var irrGroup = _shaders.Irradiance.CreateBindGroup0(device, _irradianceLayout,
            _irradianceUniform.Buffer, _scratchMipArrays[CaptureLevels - 1], ProbesBuffer,
            ubIrradianceOffset: _irradianceUniform.OffsetBytes, ubIrradianceSize: _irradianceUniform.Size,
            probesSize: ProbesBufferBytes);

        var faceGroups = new BindGroup[CubeFaces.Count];
        var prefilterGroups = new BindGroup[ReflectionLevels];
        try
        {
            for (var f = 0; f < CubeFaces.Count; f++)
            {
                faceGroups[f] = _shaders.Capture.CreateBindGroup0(device, _captureLayout,
                    _faceUniforms[f].Buffer, lightsBuf, sunShadows.ReceiverUniforms.Buffer,
                    sunShadows.MapView, sunShadows.ShadowSampler, sunShadows.GlassMapView, sunShadows.GlassSampler,
                    lightShadows.MapView(0), lightShadows.MapView(1), lightShadows.MapView(2), lightShadows.Sampler,
                    ubCaptureOffset: _faceUniforms[f].OffsetBytes, ubCaptureSize: _faceUniforms[f].Size,
                    lightsBufferSize: lightsSize,
                    ubShadowOffset: sunShadows.ReceiverUniforms.OffsetBytes, ubShadowSize: sunShadows.ReceiverUniforms.Size);
            }

            for (var m = 0u; m < ReflectionLevels; m++)
            {
                prefilterGroups[m] = _shaders.Prefilter.CreateBindGroup0(device, _prefilterLayout,
                    _prefilterUniforms[m].Buffer, _scratchCubeView, sky.Sampler, _arrayMipTargets[index, m],
                    ubPrefilterOffset: _prefilterUniforms[m].OffsetBytes, ubPrefilterSize: _prefilterUniforms[m].Size);
            }

            using var commands = device.CreateCommandEncoder(new CommandEncoderDescriptor { Label = $"ProbeCapture_{index}" });

            // 1. Seed all 6 faces with the open sky.
            using (var skyPass = commands.BeginComputePass(new ComputePassDescriptor
                       { Label = "Probe Sky", TimestampWrites = timer?.Pass(RenderPassNames.Probes) }))
            {
                skyPass.SetPipeline(_skyPipeline);
                skyPass.SetBindGroup(0, skyGroup);
                DispatchCube(skyPass, CaptureSize);
            }

            // 2. Cull static level draws once for the probe's capture sphere, then render all 6 faces.
            var reach = new Vector3(CaptureFar);
            var draws = _probeView.Draws;
            draws.Clear();
            foreach (var draw in staticDraws)
            {
                if (draw.Transparent || (draw.MeshPending && !drawPending)) continue;
                if (draw.WorldBounds is var (from, to) && !Overlap(probe.Position - reach, probe.Position + reach, from, to))
                    continue;
                draws.Add(draw, opaqueTextures: true);
            }

            _meshlets.Cull(commands, queue, _probeView, Frustum.Box(probe.Position - reach, probe.Position + reach),
                new Vector4(probe.Position, 1), LodScale.CubeFace(CaptureSize, TexelError), null, null);

            for (var f = 0; f < CubeFaces.Count; f++)
            {
                using var pass = commands.BeginRenderPass(new RenderPassDescriptor
                {
                    Label = $"ProbeFace_{index}_{f}",
                    ColorAttachments =
                    [
                        new RenderPassColorAttachment
                        {
                            View = _scratchFaceTargets[f],
                            LoadOp = LoadOp.Load,
                            StoreOp = StoreOp.Store,
                        },
                    ],
                    DepthStencilAttachment = new RenderPassDepthStencilAttachment
                    {
                        View = _scratchDepthView,
                        DepthLoadOp = LoadOp.Clear,
                        DepthStoreOp = StoreOp.Discard,
                        DepthClearValue = 0.0f,
                        StencilReadOnly = true,
                    },
                });
                pass.SetBindGroup(0, faceGroups[f]);
                _materials.DrawView(pass, _probeView, MeshletPhases.Early, _capturePipelineFor);
            }

            // 3. Downsample capture cube, GGX-prefilter into cube array, and project 9-band SH into ProbesBuffer.
            using (var computePass = commands.BeginComputePass(new ComputePassDescriptor { Label = "Probe Filter" }))
            {
                computePass.SetPipeline(_downsamplePipeline);
                for (var m = 0; m < _downsampleGroups.Length; m++)
                {
                    computePass.SetBindGroup(0, _downsampleGroups[m]);
                    DispatchCube(computePass, CaptureSize >> (m + 1));
                }

                computePass.SetPipeline(_prefilterPipeline);
                for (var m = 0; m < ReflectionLevels; m++)
                {
                    computePass.SetBindGroup(0, prefilterGroups[m]);
                    DispatchCube(computePass, ReflectionSize >> m);
                }

                computePass.SetPipeline(_irradiancePipeline);
                computePass.SetBindGroup(0, irrGroup);
                computePass.DispatchWorkgroups(1, 1, 1);
            }

            commands.FinishAndSubmit(queue);
        }
        finally
        {
            foreach (var g in faceGroups) if (g is not null) _loader.Retire(g);
            foreach (var g in prefilterGroups) if (g is not null) _loader.Retire(g);
        }

        static bool Overlap(Vector3 min, Vector3 max, Vector3 from, Vector3 to) =>
            min.X <= to.X && from.X <= max.X && min.Y <= to.Y && from.Y <= max.Y && min.Z <= to.Z && from.Z <= max.Z;

        static void DispatchCube(ComputePassEncoder pass, u32 size)
        {
            var groups = (size + WorkgroupSize - 1) / WorkgroupSize;
            pass.DispatchWorkgroups(groups, groups, CubeFaces.Count);
        }
    }

    private void WriteHeader(Queue queue, u32 count)
    {
        Span<u32> header = [count, 0, 0, 0];
        queue.WriteBuffer(ProbesBuffer, 0, header);
    }

    private void WriteProbeGeometry(Queue queue, i32 index, LevelProbe probe)
    {
        var invRot = Quaternion.Conjugate(Quaternion.Normalize(probe.Rotation));
        var axisX = Vector3.Transform(Vector3.UnitX, invRot);
        var axisY = Vector3.Transform(Vector3.UnitY, invRot);
        var axisZ = Vector3.Transform(Vector3.UnitZ, invRot);
        // Row i of invRot dots with world rel to produce local axis i:
        // local.x = dot(row0, rel), where row0 = (axisX.X, axisY.X, axisZ.X).
        Span<vec4> geometry =
        [
            new(axisX.X, axisY.X, axisZ.X, probe.Position.X),
            new(axisX.Y, axisY.Y, axisZ.Y, probe.Position.Y),
            new(axisX.Z, axisY.Z, axisZ.Z, probe.Position.Z),
            new(probe.Size.X * 0.5f, probe.Size.Y * 0.5f, probe.Size.Z * 0.5f, probe.BlendDistance),
        ];
        queue.WriteBuffer(ProbesBuffer, HeaderBytes + (u64)index * ProbeStride, geometry);
    }

    public bool IsUpToDate(ProbeShaders shaders) => _shaders == shaders;

    public void Dispose()
    {
        foreach (var g in _downsampleGroups) _loader.Retire(g);
        foreach (var v in _scratchFaceTargets) _loader.Retire(v);
        foreach (var v in _scratchMipArrays) _loader.Retire(v);
        for (var p = 0; p < MaxProbes; p++)
            for (var m = 0; m < ReflectionLevels; m++)
                _loader.Retire(_arrayMipTargets[p, m]);
        foreach (var u in _faceUniforms) u.Dispose();
        foreach (var u in _prefilterUniforms) u.Dispose();
        _irradianceUniform.Dispose();
        _probeLights.Dispose();
        _probeView.Dispose();
        _loader.Retire(_scratchCubeView);
        _loader.Retire(_scratchDepthView);
        _loader.Retire(ReflectionArrayView);
        _loader.Retire(_scratchCube);
        _loader.Retire(_scratchDepth);
        _loader.Retire(_reflectionArray);
        _loader.Retire(ProbesBuffer);
        _loader.Retire(_skyPipeline);
        _loader.Retire(_downsamplePipeline);
        _loader.Retire(_prefilterPipeline);
        _loader.Retire(_irradiancePipeline);
        _loader.Retire(_capturePipeline);
        _loader.Retire(_captureDoubleSidedPipeline);
        _loader.Retire(_skyLayout);
        _loader.Retire(_captureLayout);
        _loader.Retire(_downsampleLayout);
        _loader.Retire(_prefilterLayout);
        _loader.Retire(_irradianceLayout);
    }
}
