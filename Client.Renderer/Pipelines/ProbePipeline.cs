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
/// A probe keeps its slot and its picture while others come and go, and is captured again when something it can see
/// changed. Until then it shows what it saw before.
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

    /// <summary>A probe's place in <see cref="ProbesBuffer"/> and in the cube array; free without a probe.</summary>
    /// <param name="Captured">Has a picture, maybe an old or a passing one. Only those are drawn with.</param>
    /// <param name="Surroundings">What was around it when it was captured; null if it must be captured again.</param>
    /// <param name="Detail">Whether what it sees is there as finely as it needs.</param>
    private record struct Slot(LevelProbe? Probe, bool Captured, i32? Surroundings, SeenDetail Detail);

    /// <summary>
    /// How far finer parts are for a probe to be captured. The first walk that has it tells the loader what it needs; those
    /// after it see whether that has arrived.
    /// </summary>
    private enum SeenDetail { Unknown, Asking, Asked, Sharp }

    private readonly Slot[] _slots = new Slot[MaxProbes];

    /// <summary>The used slots by descending priority.</summary>
    private readonly List<i32> _order = [];

    /// <summary>The slots in the current walk, see <see cref="BeginLook"/>.</summary>
    private readonly List<i32> _lookedAt = [];

    private IReadOnlyList<LevelLight> _lights = [];

    /// <summary>Something changed somewhere, so each probe has to look whether it is near.</summary>
    private bool _lookAround;
    private readonly StaticDraws _staticDraws = new(shaded: true);
    private (Vector3 ToSun, Vector3 Sunlight, f32 Overcast)? _skySignature;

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

        WriteHeader(loader.Gpu.Queue);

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
    public i32 Waiting => _lookAround ? _order.Count : _order.Count(slot => _slots[slot].Surroundings is null);

    /// <summary>Probes that have a picture and are drawn with.</summary>
    public i32 ActiveCount => _order.Count(slot => _slots[slot].Captured);

    /// <summary>
    /// Begins a walk over what the probes to be captured see. Each gets its <see cref="EndLook"/> by its place in the list,
    /// unless the level's probes changed until then.
    /// </summary>
    public void BeginLook(List<Vector3> positions)
    {
        positions.Clear();
        _lookedAt.Clear();
        foreach (var used in _order)
        {
            ref var slot = ref _slots[used];
            if (slot.Surroundings is not null) continue;
            if (slot.Detail == SeenDetail.Unknown) slot.Detail = SeenDetail.Asking;
            _lookedAt.Add(used);
            positions.Add(slot.Probe!.Position);
        }
    }

    /// <summary>How many probes the current walk has.</summary>
    public i32 LookedAt => _lookedAt.Count;

    /// <param name="isWaiting">Whether finer parts of what the probe sees are on their way.</param>
    public void EndLook(i32 index, bool isWaiting)
    {
        ref var slot = ref _slots[_lookedAt[index]];
        slot.Detail = slot.Detail switch
        {
            // Something changed while the walk was under way.
            SeenDetail.Unknown => SeenDetail.Unknown,
            SeenDetail.Asking => SeenDetail.Asked,
            _ => isWaiting ? SeenDetail.Asked : SeenDetail.Sharp,
        };
    }

    /// <summary>
    /// Sets the probes of the current level; of too many, those with the highest priority. Probes that were there before
    /// stay as they are.
    /// </summary>
    /// <param name="lights">Of the level; a probe is captured again when one near it changes.</param>
    public void SetProbes(Queue queue, IReadOnlyList<LevelProbe>? probes, IReadOnlyList<LevelLight>? lights)
    {
        List<LevelProbe> wanted = [.. (probes ?? []).Distinct().OrderByDescending(probe => probe.Priority).Take(MaxProbes)];
        for (var i = 0; i < _slots.Length; i++)
            if (_slots[i].Probe is { } probe && !wanted.Contains(probe)) _slots[i] = default;

        _order.Clear();
        foreach (var probe in wanted)
        {
            var slot = Array.FindIndex(_slots, used => used.Probe == probe);
            if (slot < 0)
            {
                slot = Array.FindIndex(_slots, free => free.Probe is null);
                _slots[slot] = new Slot(probe, false, null, SeenDetail.Unknown);
                WriteProbeGeometry(queue, slot, probe);
            }

            _order.Add(slot);
        }

        _lights = lights ?? [];
        _lookAround = true;
        WriteHeader(queue);
    }

    /// <summary>Marks all probes dirty so they recapture (e.g. after lighting changes).</summary>
    public void Invalidate()
    {
        foreach (ref var slot in _slots.AsSpan()) slot.Surroundings = null;
    }

    /// <summary>
    /// Captures at most one pending probe per frame once static geometry finishes uploading. One without a picture gets a
    /// passing one at once; the one that stays is made when no finer parts of what it sees are on their way, its lights
    /// have come on, and the sun's shadows show all that is there.
    /// Must run after <see cref="SkyPipeline.Update"/>, <see cref="SunShadowPipeline"/>, and <see cref="LightShadowPipeline"/>.
    /// </summary>
    /// <param name="uploading">Whether first parts of the level's own meshes and textures are still to come.</param>
    /// <param name="getsFiner">Whether anything has finer parts, so that there are walks, see <see cref="BeginLook"/>.</param>
    public void Update(
        Queue queue,
        IReadOnlyList<PbrInstancedMeshBuffer> staticDraws,
        bool drawPending,
        bool uploading,
        bool getsFiner,
        SceneLights sceneLights,
        Sun sun,
        SkyLight skyLight,
        Vector3 ambientColor,
        SunShadowPipeline sunShadows,
        SkyPipeline sky,
        LightShadowPipeline lightShadows,
        GpuTimer? timer)
    {
        if (_order.Count == 0)
        {
            _lookAround = false;
            return;
        }

        _lookAround |= !_staticDraws.Update(staticDraws, drawPending, out var changes) || !changes.IsEmpty;
        var sunlight = skyLight.Enabled ? Sun.ColorAboveAir * Math.Max(skyLight.Brightness, 0f) : Vector3.Zero;
        var skySig = (sun.ToSun, sunlight, skyLight.Overcast);
        if (_skySignature != skySig) Invalidate();
        _skySignature = skySig;

        if (uploading)
        {
            foreach (var used in _order) _slots[used].Detail = SeenDetail.Unknown;
            return;
        }

        if (_lookAround)
        {
            _lookAround = false;
            foreach (var used in _order)
            {
                ref var seen = ref _slots[used];
                if (seen.Surroundings == SurroundingsOf(seen.Probe!, staticDraws, drawPending)) continue;
                (seen.Surroundings, seen.Detail) = (null, SeenDetail.Unknown);
            }
        }

        var next = _order.FindIndex(used => _slots[used].Surroundings is null && (!_slots[used].Captured || IsReady(_slots[used])));
        if (next < 0) return;
        ref var slot = ref _slots[_order[next]];
        CaptureProbe(queue, _order[next], slot.Probe!, staticDraws, drawPending, sceneLights, sun, ambientColor,
            sunShadows, sky, lightShadows, timer);
        if (IsReady(slot))
        {
            slot.Surroundings = SurroundingsOf(slot.Probe!, staticDraws, drawPending);
            slot.Detail = SeenDetail.Unknown; // Nothing keeps it loaded from here on.
        }

        if (slot.Captured) return;
        slot.Captured = true;
        WriteHeader(queue);

        bool IsReady(in Slot slot) => (!getsFiner || slot.Detail == SeenDetail.Sharp) && !sunShadows.MissesChanges &&
                                      !sceneLights.AnyComingOn(lightShadows, slot.Probe!.Position, CaptureFar);
    }

    /// <summary>A fingerprint of the draws and lights that a capture of the probe has in it.</summary>
    private i32 SurroundingsOf(LevelProbe probe, IReadOnlyList<PbrInstancedMeshBuffer> staticDraws, bool drawPending)
    {
        var hash = new HashCode();
        foreach (var draw in staticDraws)
        {
            if (!IsCaptured(probe, draw, drawPending)) continue;
            hash.Add(StaticDraws.LookOf(draw, shaded: true));
            hash.Add(draw.WorldBounds);
        }

        foreach (var light in _lights)
            if (Vector3.Distance(light.Position, probe.Position) <= CaptureFar + light.Radius) hash.Add(light);
        return hash.ToHashCode();
    }

    private static bool IsCaptured(LevelProbe probe, PbrInstancedMeshBuffer draw, bool drawPending)
    {
        if (draw.Transparent || (draw.MeshPending && !drawPending)) return false;
        if (draw.WorldBounds is not var (from, to)) return true;
        if (probe.SkipsInside && IsInside(probe, from, to)) return false;
        var (min, max) = (probe.Position - new Vector3(CaptureFar), probe.Position + new Vector3(CaptureFar));
        return min.X <= to.X && from.X <= max.X && min.Y <= to.Y && from.Y <= max.Y && min.Z <= to.Z && from.Z <= max.Z;
    }

    /// <summary>Whether all of a box is inside the probe's.</summary>
    internal static bool IsInside(LevelProbe probe, Vector3 from, Vector3 to)
    {
        for (var corner = 0; corner < 8; corner++)
        {
            var place = new Vector3((corner & 1) == 0 ? from.X : to.X, (corner & 2) == 0 ? from.Y : to.Y, (corner & 4) == 0 ? from.Z : to.Z);
            var local = Vector3.Abs(Vector3.Transform(place - probe.Position, Quaternion.Conjugate(probe.Rotation))) * 2;
            if (local.X > probe.Size.X || local.Y > probe.Size.Y || local.Z > probe.Size.Z) return false;
        }

        return true;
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
                if (IsCaptured(probe, draw, drawPending)) draws.Add(draw, opaqueTextures: true);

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

        static void DispatchCube(ComputePassEncoder pass, u32 size)
        {
            var groups = (size + WorkgroupSize - 1) / WorkgroupSize;
            pass.DispatchWorkgroups(groups, groups, CubeFaces.Count);
        }
    }

    /// <summary>Which slots are drawn with, in which order; see <c>ProbeCommon.ProbeSlot</c>.</summary>
    private void WriteHeader(Queue queue)
    {
        var (count, order) = (0, 0ul);
        foreach (var slot in _order)
            if (_slots[slot].Captured) order |= (u64)slot << (4 * count++);
        Span<u32> header = [(u32)count, (u32)order, (u32)(order >> 32), 0];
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
