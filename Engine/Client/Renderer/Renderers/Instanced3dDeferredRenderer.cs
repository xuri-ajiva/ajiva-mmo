using Engine.Client.Renderer.ClientCommon;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using Engine.Client.Renderer.Culling;
using Engine.Client.Renderer.Detail;
using Engine.Client.Renderer.Instancing;
using Engine.Client.Renderer.Particles;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Pipelines;
using Engine.Client.Renderer.Profiling;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.Shadows;
using Engine.Client.Renderer.VirtualFramebuffers;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Systems;
using GlmSharp;
using Engine.Interception;
using WebGpuSharp;

namespace Engine.Client.Renderer.Renderers;

public class Instanced3dDeferredRenderer(
    ILogger<Instanced3dDeferredRenderer> logger,
    IShaderManager shaderManager,
    ResourceManager loader,
    ICamera camera,
    Scene scene,
    IRenderableInstanceCollectionBuilder renderBuilder,
    NClientEcsWorld world,
    IEnumerable<IEntityDrawSource>? drawSources = null,
    IEnumerable<IDebugLineSource>? debugLineSources = null)
{
    private readonly DebugLines _debugLines = new();

    private readonly ILogger<Instanced3dDeferredRenderer> _logger = logger;
    private readonly IShaderManager _shaderManager = shaderManager;
    private readonly ResourceManager _loader = loader;

    /// <summary>The world currently rendered. Switch via <see cref="SetWorld"/>.</summary>
    public RenderWorld ActiveWorld { get; private set; } = new("Live", isLive: true, world, scene, renderBuilder, camera,
        drawSources: drawSources?.ToArray() ?? [], debugLineSources: debugLineSources?.ToArray() ?? []);

    private Scene _scene => ActiveWorld.Scene;
    private IRenderableInstanceCollectionBuilder _renderBuilder => ActiveWorld.RenderBuilder;
    private NClientEcsWorld _world => ActiveWorld.World;
    private ICamera _camera => ActiveWorld.Camera;
    private IReadOnlyList<IDebugLineSource> _debugLineSources => ActiveWorld.DebugLineSources;
    internal RenderableInstanceCollection DynamicInstances => ActiveWorld.DynamicInstances;

    private CameraView _view; // What this frame's picture is taken from.
    private CameraView _cullView; // What decides what is in it; the same, unless somebody looks on from outside.
    private bool _observed;

    /// <summary>Switches the active <see cref="RenderWorld"/> and resets all cross-frame/cached GPU state so no artifacts leak across worlds.</summary>
    public void SetWorld(RenderWorld next)
    {
        if (ReferenceEquals(ActiveWorld, next)) return;

        if (_extrasDrawn > 0)
        {
            var prevMeshes = ActiveWorld.DynamicInstances.Meshes;
            if (_extrasDrawn <= prevMeshes.Count)
                prevMeshes.RemoveRange(prevMeshes.Count - _extrasDrawn, _extrasDrawn);
            _extrasDrawn = 0;
        }

        ActiveWorld = next;
        _sceneRenderCollection = null;
        (_appliedLevelData, _levelDataApplied) = (null, false);
        _lastZoneEnvironment = null;
        _depthPyramidIsCurrent = false;
        PixelReadResult = null;
        // Reset per-scene lighting/atmosphere settings so switching worlds never carries over stale sky/fog/sun state.
        Sun = new();
        SkyLight = new();
        Fog = new();
        Bloom = new();
        DepthOfField = new();
        AutoExposure = new();
        ColorGrading = new();
        CameraLook = new();
        Reflections = new();
        AmbientColor = new(0.15f, 0.17f, 0.22f);
        CutCamera();
        _sunShadowPipeline?.Invalidate();
        _lightShadowPipeline?.Invalidate();
        _probePipeline?.Invalidate();
        next.RenderBuilder.RequestReBuild();
    }

    /// <summary>Keeps the light of the last frames out of the next one, which shows another place.</summary>
    public void CutCamera()
    {
        _fogPipeline?.ResetHistory();
        _indirectLightPipeline?.ResetHistory();
        _reflectionPipeline?.ResetHistory();
        _defocusPipeline?.ResetHistory();
        _exposurePipeline?.ResetHistory();
    }

    /// <summary>Puts the fog back to where it was before the wind carried it, and lights that move back to where they started.</summary>
    public void RestartMotion()
    {
        _fogPipeline?.ResetDrift();
        _sceneLights.Restart();
    }

    /// <summary>How many draws of <see cref="RenderWorld.DrawSources"/> were put at the end of the dynamic draws last frame.</summary>
    private i32 _extrasDrawn;
    private RenderableInstanceCollection? _sceneRenderCollection;
    private LevelRenderData? _appliedLevelData;

    /// <summary>False until the active world's level data, or that it has none, reached the lights and probes.</summary>
    private bool _levelDataApplied;
    private ResolvedEnvironment? _lastZoneEnvironment;

    private GBuffer? _sceneGBuffer;
    private RenderTexture? _finalSceneTexture;
    private SceneLights _sceneLights = null!;
    private GpuScratchBuffer _lightsBuffer = null!;
    private u32 _totalLightCount;

    public ref bool Enabled => ref _enabled;
    public uvec2 PixelReadRequest { get; set; }
    public ObjectSamplingShader.Result? PixelReadResult;

    private FogPipeline? _fogPipeline;
    private SceneMergePipeline? _sceneMergePipeline;
    private ExposurePipeline? _exposurePipeline;
    private DefocusPipeline? _defocusPipeline;
    private BlurChain? _bloomBlur;
    private CompositorPipeline? _compositorPipeline;
    private PbrPipeline? _pbrPipeline;
    private ForwardPlusPipeline? _forwardPipeline;
    private VisibilityPipeline? _visibilityPipeline;
    private IndirectLightPipeline? _indirectLightPipeline;
    private ReflectionPipeline? _reflectionPipeline;
    private SunShadowPipeline? _sunShadowPipeline;
    private MeshletPipeline? _meshletPipeline;
    private MeshletView? _cameraView;
    private MeshletView? _transparentView;
    private bool _depthPyramidIsCurrent; // Whether it holds this frame's depth.
    private MeshletCounter? _cameraCounter;
    private readonly ViewDrawList _cameraDraws = new();
    private PixelSamplingPipeline? _samplingPipeline;
    private WboitPipeline? _transparentPipeline;
    private SkyPipeline? _skyPipeline;
    private SkinningPipeline? _skinningPipeline;
    private ProbePipeline? _probePipeline;
    private LightShadowPipeline? _lightShadowPipeline;
    private ParticlePipeline? _particlePipeline;
    private GizmoPipeline? _gizmoPipeline;
    private DebugLinePipeline? _debugLinePipeline;
    private bool _enabled = true;
    internal GizmoShader.SceneUniform GizmoUniform = new() { GizmoPixelSize = 5f };

    /// <summary>How the lit scene is turned into screen colors; read every frame.</summary>
    public ColorGrading ColorGrading { get; set; } = new();

    /// <summary>What the camera itself does to the picture; read every frame.</summary>
    public CameraLook CameraLook { get; set; } = new();

    /// <summary>Haze in the air and the light that shows in it; read every frame.</summary>
    public Fog Fog { get; set; } = new();

    /// <summary>Adjusts the exposure to how bright the picture is; read every frame.</summary>
    public AutoExposure AutoExposure { get; set; } = new();

    /// <summary>Whether to read the exposure back, for <see cref="CurrentExposure"/>.</summary>
    public bool ReadExposure { get; set; }

    /// <summary>The exposure a few frames ago; null unless <see cref="ReadExposure"/> is on.</summary>
    public ExposureReading? CurrentExposure => ReadExposure ? _exposurePipeline?.Latest : null;

    /// <summary>The glow around bright things; read every frame.</summary>
    public Bloom Bloom { get; set; } = new();

    /// <summary>The blur of what is out of focus; read every frame.</summary>
    public DepthOfField DepthOfField { get; set; } = new();

    /// <summary>How opaque meshes are lit; read every frame.</summary>
    public RenderPath RenderPath { get; set; } = RenderPath.VisibilityBuffer;

    /// <summary>Samples per pixel of the visibility buffer; read every frame.</summary>
    public EdgeSampling EdgeSampling { get; set; }

    /// <summary>Whether the last frame had <see cref="EdgeSampling.Fine"/> edges.</summary>
    public bool HasFineEdges => _visibilityPipeline?.TexelsAcross > 1;

    private i32 _framesWithoutHair = FramesToKeepFineEdges;
    private const i32 FramesToKeepFineEdges = 300; // Changing it makes new textures, so not at every turn of the head.

    /// <summary>Leaves out opaque meshlets hidden behind nearer ones; read every frame.</summary>
    public bool OcclusionCulling { get; set; } = true;

    /// <summary>Screen-space ambient occlusion and indirect light, not with deferred; read every frame.</summary>
    public IndirectLighting IndirectLighting { get; set; } = new();

    /// <summary>Whether surfaces mirror what is on the screen, not with deferred; read every frame.</summary>
    public Reflections Reflections { get; set; } = new();

    /// <summary>Needs <see cref="ParticleSystem.Enabled"/>; read every frame.</summary>
    public Rain Rain { get; set; } = new();

    /// <summary>Shadows of the first directional light, not with deferred; read every frame.</summary>
    public SunShadows SunShadows { get; set; } = new();

    /// <summary>Shadows of point lights, not with deferred; read every frame.</summary>
    public LightShadows LightShadows { get; set; } = new();

    /// <summary>How coarse meshes may get; read every frame.</summary>
    public MeshDetail MeshDetail { get; set; } = new();

    /// <summary>What colors surfaces. The colors glow, so changing it drops the light that built up from the last ones.</summary>
    public SurfaceView SurfaceView
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            CutCamera();
        }
    }

    /// <summary>
    /// How often to look for meshes and textures that should be loaded in more detail, or in less. In large scenes that
    /// takes several frames. Zero looks at everything in every frame.
    /// </summary>
    public TimeSpan DetailInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    private readonly DetailWalk _detailWalk = new();
    private readonly List<Vector3> _probePositions = []; // Of the probes to be captured.
    private readonly List<(ShadowLight Light, u32 FaceSize)> _lightMaps = [];
    private i64 _detailsLookedAt;
    private bool _looking;
    private i32 _firstCascade, _firstLight; // Among the views of _detailWalk.

    /// <summary>Light shadow maps drawn in the last frame, and those still waiting for their turn.</summary>
    public (i32 Drawn, i32 Waiting) LightShadowMaps =>
        _lightShadowPipeline is { } shadows ? (shadows.Drawn, shadows.Waiting) : default;

    /// <summary>Sun shadow maps that are out of date and wait for their turn.</summary>
    public i32 WaitingSunShadows => _sunShadowPipeline?.Waiting ?? 0;

    /// <summary>Local room reflection/irradiance probes still waiting to be captured.</summary>
    public i32 PendingProbes => _probePipeline?.Waiting ?? 0;

    /// <summary>Whether any dynamic entity meshes, materials, or animation clips are still loading.</summary>
    public bool PendingEntityAssets => _renderBuilder.HasPendingAssets;

    /// <summary>Extra lights strewn over the level, to try out many.</summary>
    public i32 ExtraLights { get; set; }

    /// <summary>Where the sun stands and with it the color of its light.</summary>
    public Sun Sun { get; set; } = new();

    /// <summary>What of <see cref="Sun"/> gets through the clouds of <see cref="SkyLight"/>.</summary>
    private Sun _shiningSun = new();

    private (Sun Sun, f32 Overcast) _cloudedSun = (new Sun(), 0);

    /// <summary>Whether the time of day runs, at <see cref="SunSpeed"/>.</summary>
    public bool SunMoves { get; set; }

    /// <summary>Hours of the day that pass per second while <see cref="SunMoves"/>.</summary>
    public f32 SunSpeed { get; set; } = 0.5f;

    /// <summary>Whether lights that orbit or flicker do; off, they stay as they are.</summary>
    public bool LightsMove { get; set; } = true;

    /// <summary>Opaque draws the camera's view kept in the last frame, and those outside it.</summary>
    public (i32 Drawn, i32 Culled) CameraDraws => (_cameraDraws.Draws.Count, _cameraDraws.Culled);

    /// <summary>Whether to count what the camera's view draws, for <see cref="CameraMeshlets"/>.</summary>
    public bool CountMeshlets { get; set; }

    /// <summary>What the camera's view drew a few frames ago; null unless <see cref="CountMeshlets"/> is on.</summary>
    public MeshletCounts? CameraMeshlets => CountMeshlets ? _cameraCounter?.Latest : null;

    /// <summary>What each shadow cascade did in the last frame; empty while shadows are off.</summary>
    public ReadOnlySpan<ShadowCascadeStats> SunShadowStats =>
        _sunShadowPipeline is { } shadows ? shadows.Stats : default;

    /// <summary>
    /// When set, every frame times its passes on it; the caller reads the times after the frame. The renderer doesn't own it.
    /// </summary>
    public GpuTimer? GpuTimer { get; set; }

    /// <summary>The sky behind the scene and its light; read every frame.</summary>
    public SkyLight SkyLight { get; set; } = new();

    /// <summary>Linear light arriving from every direction alike, on top of the sky's; read every frame.</summary>
    public Vector3 AmbientColor { get; set; }

    /// <summary>Applies a loaded level's environment settings automatically when the level swaps in.</summary>
    public bool ApplyLevelEnvironment { get; set; } = true;

    /// <summary>The last frame's lit scene in linear light, before fog and exposure; to check it.</summary>
    public Texture? LitScene =>
        _sceneGBuffer is not null && _sceneGBuffer.TryGetCompositorOutputView(out var lit, out _, out _, out _, out _, out _)
            ? lit.Tex
            : null;

    /// <summary>GPU compute particle simulation, presets, and P8c debris fields of the active world.</summary>
    public ParticleSystem Particles => ActiveWorld.Particles;

    public void Initiallize()
    {
        _logger.LogDebug("Creating View Buffers");

        _sceneGBuffer = GBuffer.Create(
            _loader,
            // PBR Formats
            // Stored as sRGB so dark base colors keep their precision; reads give linear values.
            baseColorAlphaFormat: TextureFormat.BGRA8UnormSrgb, // Index 0
            worldNormalFormat: TextureFormat.RGB10A2Unorm, // Index 1
            metallicRoughnessAoFormat: TextureFormat.RGBA8Unorm, // Index 2
            emissiveFormat: TextureFormat.RGBA16Float, // Index 3 // R11G11B10Float
            // Other Formats
            objectAndInstanceIdFormat: TextureFormat.RG32Uint, // Index 4
            accumFormat: TextureFormat.RGBA16Float, // Index 5: blendable and filterable without optional features
            revealFormat: TextureFormat.R8Unorm, // Index 6
            // Gizmo lines in screen colors, put over the scene after tone mapping.
            overlayFormat: TextureFormat.BGRA8Unorm, // Index 7
            // Depth/Stencil
            depthStencilFormat: TextureFormat.Depth32Float, // Or Depth24PlusStencil8
            label: "SceneGBuffer_PBR"
        );

        // Holds sRGB-encoded values in a UNORM texture, so the browser can copy it to its canvas and ImGui can show it
        // without either decoding it again.
        _finalSceneTexture = RenderTexture.Create(_loader, TextureFormat.BGRA8Unorm, label: "FinalSceneTexture");

        _logger.LogDebug("Creating Model Buffers");

        _logger.LogDebug("Creating uniform resources");
        _sceneLights = new SceneLights();
        _lightsBuffer = new GpuScratchBuffer(_loader, "LightBuffer", BufferUsage.Storage | BufferUsage.CopyDst);

        CreatePipelines();

        _logger.LogDebug("Done");
    }

    [TraceInterception]
    [MemberNotNull(nameof(_fogPipeline), nameof(_sceneMergePipeline), nameof(_exposurePipeline), nameof(_defocusPipeline), nameof(_bloomBlur),
        nameof(_compositorPipeline), nameof(_pbrPipeline), nameof(_forwardPipeline),
        nameof(_samplingPipeline), nameof(_transparentPipeline), nameof(_particlePipeline), nameof(_gizmoPipeline),
        nameof(_indirectLightPipeline), nameof(_sunShadowPipeline), nameof(_meshletPipeline), nameof(_cameraView),
        nameof(_visibilityPipeline), nameof(_skinningPipeline), nameof(_reflectionPipeline))]
    private void CreatePipelines()
    {
        var compositor = _shaderManager.GetCurrentShader<ICompositorShader>();
        var pbrDeferred = _shaderManager.GetCurrentShader<IPbrDeferredLightingShader>();
        var pbrGBuffer = _shaderManager.GetCurrentShader<IPbrGBufferShader>();
        var objectSamplingShader = _shaderManager.GetCurrentShader<IObjectSamplingShader>();
        var gizmoShader = _shaderManager.GetCurrentShader<IGizmoShader>();
        var pbrForward = _shaderManager.GetCurrentShader<IPbrForwardShader>();
        var clusterCulling = _shaderManager.GetCurrentShader<IClusterLightCullingShader>();
        var depthPrepass = _shaderManager.GetCurrentShader<IPbrDepthPrepassShader>();
        var visibilityBitmask = _shaderManager.GetCurrentShader<IVisibilityBitmaskShader>();
        var indirectAccumulate = _shaderManager.GetCurrentShader<IIndirectAccumulateShader>();
        var indirectDenoise = _shaderManager.GetCurrentShader<IIndirectDenoiseShader>();
        var colorDownsample = _shaderManager.GetCurrentShader<IColorDownsampleShader>();
        var shadowDepth = _shaderManager.GetCurrentShader<IShadowDepthShader>();

        var meshletShaders = MeshletShaders.From(_shaderManager);

        _cameraView ??= new MeshletView(_loader, "Camera");
        _transparentView ??= new MeshletView(_loader, "Transparent");
        var meshletsChanged = false;
        if (_meshletPipeline?.IsUpToDate(meshletShaders) != true)
        {
            _meshletPipeline?.Dispose();
            _meshletPipeline = new MeshletPipeline(_loader, meshletShaders);
            meshletsChanged = true;
        }

        var materialLayoutsChanged = false;
        if (_pbrPipeline?.IsUpToDate(pbrGBuffer, pbrDeferred) != true)
        {
            _pbrPipeline?.Dispose();
            _pbrPipeline = PbrPipeline.Create(_loader, pbrGBuffer, pbrDeferred, _sceneGBuffer!);
            materialLayoutsChanged = true;
        }

        var lightingChanged = false;
        if (materialLayoutsChanged || _forwardPipeline?.IsUpToDate(pbrForward, depthPrepass, clusterCulling) != true)
        {
            _forwardPipeline?.Dispose();
            _forwardPipeline = new ForwardPlusPipeline(_loader, pbrForward, depthPrepass, clusterCulling, _pbrPipeline,
                _sceneGBuffer!);
            lightingChanged = true;
        }

        // The rest needs only those three, so it starts side by side. Usually nothing changed and nothing is allocated:
        // the closures capture only this object.
        List<Action>? work = null;
        var visibilityShaders = VisibilityShaders.From(_shaderManager);
        if (lightingChanged || _visibilityPipeline?.IsUpToDate(visibilityShaders) != true)
        {
            (work ??= []).Add(() =>
            {
                _visibilityPipeline?.Dispose();
                _visibilityPipeline = new VisibilityPipeline(_loader, VisibilityShaders.From(_shaderManager), _pbrPipeline,
                    _forwardPipeline, _sceneGBuffer!);
            });
        }

        if (materialLayoutsChanged || meshletsChanged || _sunShadowPipeline?.IsUpToDate(shadowDepth) != true)
        {
            (work ??= []).Add(() =>
            {
                _sunShadowPipeline?.Dispose();
                _sunShadowPipeline = new SunShadowPipeline(_loader, _shaderManager.GetCurrentShader<IShadowDepthShader>(),
                    _pbrPipeline, _meshletPipeline);
            });
        }

        if (materialLayoutsChanged || meshletsChanged || _lightShadowPipeline?.IsUpToDate(shadowDepth) != true)
        {
            (work ??= []).Add(() =>
            {
                _lightShadowPipeline?.Dispose();
                _lightShadowPipeline = new LightShadowPipeline(_loader, _shaderManager.GetCurrentShader<IShadowDepthShader>(),
                    _pbrPipeline, _meshletPipeline);
            });
        }

        if (_indirectLightPipeline?.IsUpToDate(visibilityBitmask, indirectAccumulate, indirectDenoise, colorDownsample) != true)
        {
            (work ??= []).Add(() =>
            {
                _indirectLightPipeline?.Dispose();
                _indirectLightPipeline = new IndirectLightPipeline(_loader,
                    _shaderManager.GetCurrentShader<IVisibilityBitmaskShader>(),
                    _shaderManager.GetCurrentShader<IIndirectAccumulateShader>(),
                    _shaderManager.GetCurrentShader<IIndirectDenoiseShader>(),
                    _shaderManager.GetCurrentShader<IColorDownsampleShader>(), _sceneGBuffer!);
            });
        }

        var reflectionShaders = ReflectionShaders.From(_shaderManager);
        if (_reflectionPipeline?.IsUpToDate(reflectionShaders) != true)
        {
            (work ??= []).Add(() =>
            {
                _reflectionPipeline?.Dispose();
                _reflectionPipeline = new ReflectionPipeline(_loader, ReflectionShaders.From(_shaderManager), _sceneGBuffer!);
            });
        }

        var skyShaders = SkyShaders.From(_shaderManager);
        if (_skyPipeline?.IsUpToDate(skyShaders) != true)
        {
            (work ??= []).Add(() =>
            {
                _skyPipeline?.Dispose();
                _skyPipeline = new SkyPipeline(_loader, SkyShaders.From(_shaderManager));
            });
        }

        var skinningShader = _shaderManager.GetCurrentShader<ISkinningShader>();
        var skinningBoundsShader = _shaderManager.GetCurrentShader<ISkinningBoundsShader>();
        if (_skinningPipeline?.IsUpToDate(skinningShader, skinningBoundsShader) != true)
        {
            (work ??= []).Add(() =>
            {
                _skinningPipeline?.Dispose();
                _skinningPipeline = new SkinningPipeline(_loader, _shaderManager.GetCurrentShader<ISkinningShader>(),
                    _shaderManager.GetCurrentShader<ISkinningBoundsShader>());
            });
        }

        var probeShaders = ProbeShaders.From(_shaderManager);
        if (materialLayoutsChanged || meshletsChanged || _probePipeline?.IsUpToDate(probeShaders) != true)
        {
            (work ??= []).Add(() =>
            {
                _probePipeline?.Dispose();
                _probePipeline = new ProbePipeline(_loader, ProbeShaders.From(_shaderManager), _pbrPipeline, _meshletPipeline);
                _probePipeline.SetProbes(_loader.Gpu.Queue, _appliedLevelData?.Probes, _appliedLevelData?.Lights);
            });
        }

        var fogShaders = FogShaders.From(_shaderManager);
        if (_fogPipeline?.IsUpToDate(fogShaders) != true)
        {
            (work ??= []).Add(() =>
            {
                _fogPipeline?.Dispose();
                _fogPipeline = new FogPipeline(_loader, FogShaders.From(_shaderManager));
            });
        }

        var sceneMerge = _shaderManager.GetCurrentShader<ISceneMergeShader>();
        if (_sceneMergePipeline?.IsUpToDate(sceneMerge) != true)
        {
            (work ??= []).Add(() =>
            {
                _sceneMergePipeline?.Dispose();
                _sceneMergePipeline = new SceneMergePipeline(_loader, _shaderManager.GetCurrentShader<ISceneMergeShader>());
            });
        }

        var exposureShaders = ExposureShaders.From(_shaderManager);
        if (_exposurePipeline?.IsUpToDate(exposureShaders) != true)
        {
            (work ??= []).Add(() =>
            {
                _exposurePipeline?.Dispose();
                _exposurePipeline = new ExposurePipeline(_loader, ExposureShaders.From(_shaderManager));
            });
        }

        var defocusShaders = DefocusShaders.From(_shaderManager);
        if (_defocusPipeline?.IsUpToDate(defocusShaders) != true)
        {
            (work ??= []).Add(() =>
            {
                _defocusPipeline?.Dispose();
                _defocusPipeline = new DefocusPipeline(_loader, DefocusShaders.From(_shaderManager));
            });
        }

        var blurShaders = BlurShaders.From(_shaderManager);
        if (_bloomBlur?.IsUpToDate(blurShaders) != true)
        {
            (work ??= []).Add(() =>
            {
                _bloomBlur?.Dispose();
                _bloomBlur = new BlurChain(_loader, BlurShaders.From(_shaderManager), "Bloom");
            });
        }

        if (_compositorPipeline?.IsUpToDate(compositor) != true)
        {
            (work ??= []).Add(() =>
            {
                _compositorPipeline?.Dispose();
                _compositorPipeline = CompositorPipeline.Create(_loader,
                    _shaderManager.GetCurrentShader<ICompositorShader>(), _finalSceneTexture!.ColorFormat);
            });
        }

        if (_samplingPipeline?.IsUpToDate(objectSamplingShader) != true)
        {
            (work ??= []).Add(() =>
            {
                _samplingPipeline?.Dispose();
                _samplingPipeline = PixelSamplingPipeline.Create(_loader, _shaderManager.GetCurrentShader<IObjectSamplingShader>());
            });
        }

        if (lightingChanged || _transparentPipeline is null)
        {
            (work ??= []).Add(() =>
            {
                _transparentPipeline?.Dispose();
                _transparentPipeline = new WboitPipeline(_loader, _shaderManager.GetCurrentShader<IPbrForwardShader>(),
                    _pbrPipeline, _forwardPipeline, _sceneGBuffer!);
            });
        }

        var particleShaders = ParticleShaders.From(_shaderManager);
        if (_particlePipeline?.IsUpToDate(particleShaders) != true)
        {
            (work ??= []).Add(() =>
            {
                _particlePipeline?.Dispose();
                _particlePipeline = new ParticlePipeline(_loader, ParticleShaders.From(_shaderManager), _sceneGBuffer!);
            });
        }

        var debugLineShader = _shaderManager.GetCurrentShader<IDebugLineShader>();
        if (_debugLinePipeline?.IsUpToDate(debugLineShader) != true)
        {
            (work ??= []).Add(() =>
            {
                _debugLinePipeline?.Dispose();
                _debugLinePipeline = new DebugLinePipeline(_loader, _shaderManager.GetCurrentShader<IDebugLineShader>(),
                    _sceneGBuffer!);
            });
        }

        if (_gizmoPipeline?.IsUpToDate(gizmoShader) != true)
        {
            (work ??= []).Add(() =>
            {
                _gizmoPipeline?.Dispose();
                _gizmoPipeline = GizmoPipeline.Create(_loader, _shaderManager.GetCurrentShader<IGizmoShader>(), _sceneGBuffer!);
            });
        }

        if (work is not null) BackgroundPipelines.RunTogether(work);
        if (_fogPipeline is null || _sceneMergePipeline is null || _exposurePipeline is null || _defocusPipeline is null ||
            _bloomBlur is null || _compositorPipeline is null || _samplingPipeline is null || _transparentPipeline is null ||
            _particlePipeline is null || _gizmoPipeline is null || _indirectLightPipeline is null || _sunShadowPipeline is null ||
            _visibilityPipeline is null || _skinningPipeline is null || _reflectionPipeline is null)
            throw new UnreachableException();
    }

    [TraceInterception]
    public void Render(UpdateInfo info, RenderTarget target, Extent3D sceneViewport)
    {
        _camera.AspectRatio = sceneViewport.Width / (f32)sceneViewport.Height;
        var views = _camera.Views;
        (_cullView, _view, _observed) = (views.View, views.Shown, views.IsObserved);
        _scene.StreamLevels(_cullView.Position);
        SyncLevelData();
        ApplyActiveZones();
        if (SunMoves) Sun = Sun.After(SunSpeed * info.DeltaTime);
        if (_cloudedSun != (Sun, SkyLight.Overcast))
        {
            _cloudedSun = (Sun, SkyLight.Overcast);
            _shiningSun = Sun with { Strength = Sun.Strength * (1 - Math.Clamp(SkyLight.Overcast, 0f, 1f)) };
        }

        UniformUpdate(info, target, sceneViewport);

        // The builders keep their own draws in DynamicInstances, so the extras go after them and out again first.
        DynamicInstances.Meshes.RemoveRange(DynamicInstances.Meshes.Count - _extrasDrawn, _extrasDrawn);
        _renderBuilder.PrepareDrawEntities(DynamicInstances);

        _renderBuilder.UpdateDrawEntities(info, DynamicInstances);
        var draws = ActiveWorld.EntityDraws;
        draws.Begin();
        _renderBuilder.CollectDraws(draws);
        var built = draws.Count;
        foreach (var source in ActiveWorld.DrawSources) source.CollectDraws(draws);
        draws.CopyTo(DynamicInstances.Meshes, built);
        _extrasDrawn = draws.Count - built;
        draws.Tint();
        ActiveWorld.Emitters.Update(info.DeltaTime);
        ActiveWorld.Rain.Update(Rain, Fog.Wind, _view.Position);

        UpdateScene(target.Queue, DynamicInstances);
        UpdateDetails(sceneViewport, info.DeltaTime);
        _renderBuilder.EvaluateAnimations(info, _skinningPipeline!);
        UpdateLights(info, target.Queue, sceneViewport);

        GpuTimer?.Begin();
        if (_skinningPipeline!.QueuedJobs > 0)
        {
            using var skinCommands = CreateEncoder("Skinning_Encoder");
            _skinningPipeline.Dispatch(skinCommands, target.Queue, GpuTimer);
            skinCommands.FinishAndSubmit(target.Queue);
        }

        _skyPipeline!.Update(target.Queue, Sun, SkyLight, GpuTimer);
        _depthPyramidIsCurrent = false;
        switch (RenderPath)
        {
            case RenderPath.VisibilityBuffer:
                PrepareLights(info, target.Queue, sceneViewport);
                UpdateProbes(target.Queue);
                DrawVisibilityBufferOpaque(target.Queue, sceneViewport);
                break;
            case RenderPath.ForwardPlus:
                PrepareLights(info, target.Queue, sceneViewport);
                UpdateProbes(target.Queue);
                DrawForwardPlusOpaque(target.Queue, sceneViewport);
                break;
            default:
                DrawOpaqueMeshes(target.Queue, sceneViewport);
                // Only for the transparent meshes: opaque ones are lit in ApplyDeferredLighting.
                PrepareLights(info, target.Queue, sceneViewport);
                UpdateProbes(target.Queue);
                break;
        }

        if (CountMeshlets) (_cameraCounter ??= new MeshletCounter(_loader)).Update(target.Queue, _cameraView!);

        using (var commands = CreateEncoder("Fog_Encoder"))
        {
            _fogPipeline!.Draw(commands, target.Queue, Fog, _view, _shiningSun.ToSun, _shiningSun.Color, AmbientColor, _forwardPipeline!,
                _sunShadowPipeline!, _skyPipeline!, _lightShadowPipeline!, info.DeltaTime, GpuTimer);
            commands.FinishAndSubmit(target.Queue);
        }

        using (var commands = CreateEncoder("Particles_Simulate_Encoder"))
        {
            _particlePipeline!.Simulate(commands, target.Queue, Particles, info.DeltaTime, info.TotalTime, _view, _shiningSun,
                _forwardPipeline!, _sunShadowPipeline!, _skyPipeline!, _fogPipeline!,
                GpuTimer?.Pass(RenderPassNames.ParticlesSimulate));
            commands.FinishAndSubmit(target.Queue);
        }

        // Solid particles write lit color and depth before glass on Forward+/VisibilityBuffer; Deferred draws them
        // after ApplyDeferredLighting so the G-buffer pass doesn't overwrite or shade over them.
        if (RenderPath != RenderPath.Deferred)
        {
            using var solidCommands = CreateEncoder("Particles_Solid_Encoder");
            _particlePipeline!.DrawSolid(solidCommands, Particles);
            solidCommands.FinishAndSubmit(target.Queue);
        }

        DrawTransparentMeshes(target.Queue, sceneViewport);

        using (var commands = CreateEncoder("Particles_Draw_Encoder"))
        {
            _particlePipeline!.DrawTransparent(commands, Particles, sceneViewport.Width, sceneViewport.Height,
                GpuTimer?.Pass(RenderPassNames.ParticlesDraw));
            commands.FinishAndSubmit(target.Queue);
        }

        DrawGizmos(target.Queue, sceneViewport);
    }


    [TraceInterception]
    internal void UniformUpdate(UpdateInfo info, RenderTarget target, Extent3D sceneViewport)
    {
        _pbrPipeline!.WriteGBufferSceneUniforms(target.Queue, new PbrGBufferShader.SceneUniform
        {
            ViewRef = _view.ViewMatrix,
            ProjectionRef = _view.ProjectionMatrix,
            CameraPositionRef = _view.Position,
            Time = info.TotalTime,
            SurfaceView = (u32)SurfaceView,
        });
        GizmoUniform.ViewRef = _view.ViewMatrix;
        GizmoUniform.ProjectionRef = _view.ProjectionMatrix;
        GizmoUniform.CameraPositionRef = _view.Position;
        GizmoUniform.Time = info.TotalTime;
        GizmoUniform.ObjectId = u32.MaxValue;
        GizmoUniform.ViewportSize = new vec2(sceneViewport.Width, sceneViewport.Height);

        _gizmoPipeline!.WriteSceneUniforms(target.Queue, GizmoUniform);

        if (_sceneRenderCollection != _scene.RenderableInstances || _sceneRenderCollection == null)
        {
            _sceneRenderCollection = _scene.RenderableInstances;
            foreach (var buffer in _scene.RenderableInstances.Meshes) buffer.Write();

            foreach (var buffer in _scene.RenderableInstances.GizmoMeshes)
            {
                buffer.CreateAndWriteBuffers(target.Queue, _loader);
            }
        }
    }


    [TraceInterception]
    private void UpdateScene(Queue queue, RenderableInstanceCollection dynamicInstances)
    {
        foreach (var buffer in dynamicInstances.Meshes)
        {
            buffer.Write();
            _pbrPipeline!.UpdateTextures(buffer);
        }

        // Static textures arrive while the level streams.
        foreach (var buffer in _sceneRenderCollection!.Meshes) _pbrPipeline!.UpdateTextures(buffer);

        foreach (var buffer in _scene.RenderableInstances.GizmoMeshes)
        {
            buffer.CreateAndWriteBuffers(queue, _loader);
        }
    }

    /// <summary>
    /// Has the parts of meshes and textures loaded that show in the picture, in shadow maps or in the probes to be captured,
    /// and shadow maps drawn again that would show those that have arrived.
    /// </summary>
    private void UpdateDetails(Extent3D sceneViewport, f32 deltaTime)
    {
        if (_scene.Assets?.Details is not { } details) return;
        var (sun, lights) = (_sunShadowPipeline!, _lightShadowPipeline!);
        if (!_looking)
        {
            if (Stopwatch.GetElapsedTime(_detailsLookedAt) < DetailInterval) return;
            _detailsLookedAt = Stopwatch.GetTimestamp();
            AddDetailViews(sceneViewport);
            details.BeginLook();
            _looking = true;
        }

        // About a millisecond at 60 frames per second.
        var most = DetailInterval == TimeSpan.Zero ? TimeSpan.MaxValue : TimeSpan.FromSeconds(Math.Clamp(deltaTime / 16, 0.0005, 0.02));
        if (!_detailWalk.LookOn(_sceneRenderCollection!.Meshes, DynamicInstances.Meshes, most)) return;
        _looking = false;
        for (var i = 0; i < _probePipeline!.LookedAt; i++) _probePipeline.EndLook(i, _detailWalk.IsWaiting(1 + i));
        for (var i = 0; i < Math.Min(sun.Cascades.Length, _firstLight - _firstCascade); i++)
            sun.Invalidate(i, _detailWalk.ChangesFor(_firstCascade + i));
        for (var i = 0; i < _lightMaps.Count; i++)
            if (_detailWalk.ChangesFor(_firstLight + i) != DetailChanges.None) lights.Invalidate(_lightMaps[i].Light.Id);
        details.Update();
        if (SurfaceView != SurfaceView.Loaded) return;
        _detailWalk.Mark(_sceneRenderCollection.Meshes);
        _detailWalk.Mark(DynamicInstances.Meshes);
    }

    private void AddDetailViews(Extent3D sceneViewport)
    {
        var texelError = MeshDetail.ShadowTexelError;
        _detailWalk.Clear();
        _detailWalk.Add(DetailView.Camera(_cullView, PixelsPerRadian(_cullView, sceneViewport), MeshDetail.PixelError), DetailViewKind.Picture);
        _probePipeline!.BeginLook(_probePositions);
        foreach (var position in _probePositions)
            _detailWalk.Add(DetailView.Cube(position, ProbePipeline.CaptureFar, ProbePipeline.CaptureSize, texelError), DetailViewKind.Picture);
        _firstCascade = 1 + _probePositions.Count;
        foreach (ref readonly var cascade in _sunShadowPipeline!.Cascades)
            _detailWalk.Add(DetailView.Sun(cascade, texelError), SunShadows.ColoredGlass ? DetailViewKind.TintedShadow : DetailViewKind.Shadow);
        _firstLight = _firstCascade + _sunShadowPipeline.Cascades.Length;
        _lightShadowPipeline!.ListDrawn(_lightMaps);
        foreach (var (light, faceSize) in _lightMaps)
            _detailWalk.Add(DetailView.Cube(light.Position, light.Radius, faceSize, texelError), DetailViewKind.Shadow);
    }

    /// <summary>Applies the loaded level's lights, probes, and base environment once whenever <see cref="Scene.CurrentLevelData"/> changes.</summary>
    internal void SyncLevelData()
    {
        var current = _scene.CurrentLevelData;
        if (_levelDataApplied && ReferenceEquals(current, _appliedLevelData)) return;
        var before = _levelDataApplied ? _appliedLevelData : null;
        (_appliedLevelData, _levelDataApplied) = (current, true);
        _sceneLights.SetLevelLights(current?.Lights);
        _probePipeline?.SetProbes(_loader.Gpu.Queue, current?.Probes, current?.Lights);
        // Levels that stream in bring lights and probes, and leave what someone set by hand alone.
        if (before is not null && current is not null && before.Environment == current.Environment &&
            before.Zones.SequenceEqual(current.Zones)) return;
        _lastZoneEnvironment = null;
        _probePipeline?.Invalidate();
        if (!ApplyLevelEnvironment || current?.Environment is not { } env) return;

        ApplyResolvedEnvironment(EnvironmentBlender.ResolveBase(env));
    }

    internal void ApplyActiveZones(Vector3? positionOverride = null)
    {
        if (!ApplyLevelEnvironment || _appliedLevelData is not { Zones.Count: > 0 } data) return;
        var resolved = EnvironmentBlender.Evaluate(data.Environment, data.Zones, positionOverride ?? _cullView.Position);
        if (positionOverride is null && _lastZoneEnvironment == resolved) return;
        _lastZoneEnvironment = resolved;
        ApplyResolvedEnvironment(resolved);
    }

    internal void ApplyResolvedEnvironment(in ResolvedEnvironment resolved)
    {
        Sun = resolved.Sun;
        SkyLight = resolved.SkyLight;
        Fog = resolved.Fog;
        ColorGrading = resolved.ColorGrading;
        CameraLook = resolved.CameraLook;
        AutoExposure = resolved.AutoExposure;
        Bloom = resolved.Bloom;
        DepthOfField = resolved.DepthOfField;
        IndirectLighting = resolved.IndirectLighting;
        AmbientColor = resolved.AmbientColor;
        Reflections = resolved.Reflections;
        Rain = resolved.Rain;
    }

    private void UpdateProbes(Queue queue)
    {
        // An editor's world has its level as entities. They are captured where they are when the draws last changed.
        var surroundings = ActiveWorld.IsLive ? _sceneRenderCollection!.Meshes : DynamicInstances.Meshes;
        if (_probePipeline is { } probes) probes.TexelError = MeshDetail.ShadowTexelError;
        _probePipeline?.Update(queue, surroundings, _scene.DrawPendingMeshes, _scene.PendingUploads > 0,
            _scene.Assets is not null, _sceneLights, _shiningSun, SkyLight, AmbientColor, _sunShadowPipeline!, _skyPipeline!, _lightShadowPipeline!, GpuTimer);
    }

    /// <summary>Chooses the lights' shadow maps and writes the lights with them.</summary>
    private void UpdateLights(UpdateInfo info, Queue queue, Extent3D sceneViewport)
    {
        _sceneLights.Animate(LightsMove ? info.DeltaTime : 0, _world, (_view.Position, _view.Rays.Forward));
        _sceneLights.AddParticleFlashLights(Particles.StepFlashLights(info.DeltaTime));
        _sceneLights.AddParticleShadows(Particles);
        _sceneLights.Scatter(ExtraLights, _sceneRenderCollection!.Meshes);
        var shadows = _lightShadowPipeline!;
        var settings = RenderPath == RenderPath.Deferred ? LightShadows with { Enabled = false } : LightShadows;
        var view = new Frustum(_view.ViewProjectionMatrix);
        shadows.Update(settings, MeshDetail.ShadowTexelError, _sceneLights.Points, _sceneRenderCollection.Meshes, _scene.DrawPendingMeshes,
            DynamicInstances.Meshes, view, _view.Position, PixelsPerRadian(_view, sceneViewport),
            info.DeltaTime);
        var lights = _sceneLights.Build(_shiningSun, shadows, view);
        var hasGpuParticleLights = Particles.Enabled && Particles.ParticleLights &&
                                   _particlePipeline is { HasResolvedLights: true };
        var gpuLightCount = hasGpuParticleLights ? ParticlePipeline.MaxParticleLights : 0u;
        _totalLightCount = (u32)lights.Length + gpuLightCount;
        var lightStride = (u64)Unsafe.SizeOf<LightData>();
        var buffer = _lightsBuffer.Ensure(_totalLightCount * lightStride);
        queue.WriteBuffer(buffer, 0, lights);
        if (hasGpuParticleLights)
        {
            using var copy = CreateEncoder("ParticleLights_Encoder");
            _particlePipeline!.PlaceLights(copy, queue, buffer, (u32)lights.Length, _sceneLights.BuildParticleShadows(shadows));
            copy.FinishAndSubmit(queue);
        }
    }

    /// <summary>In the middle of the picture.</summary>
    private static f32 PixelsPerRadian(in CameraView view, Extent3D sceneViewport) =>
        // M22 is 1 / tan of half the vertical field of view.
        sceneViewport.Height * view.ProjectionMatrix.M22 / 2;

    private f32 CameraLodScale(Extent3D sceneViewport) =>
        LodScale.Perspective(PixelsPerRadian(_cullView, sceneViewport), MeshDetail.PixelError);

    private void PrepareLights(UpdateInfo info, Queue queue, Extent3D sceneViewport)
    {
        _forwardPipeline!.CullLights(queue, _view.ViewMatrix, _view.ProjectionMatrix, _view.Position,
            info.TotalTime, AmbientColor, SurfaceView, sceneViewport, _lightsBuffer.Ensure(0), _totalLightCount,
            GpuTimer?.Pass(RenderPassNames.LightCulling));
        DrawSunShadows(queue);
        using var commands = CreateEncoder("LightShadow_Encoder");
        _lightShadowPipeline!.Draw(commands, queue, _sceneRenderCollection!.Meshes, _scene.DrawPendingMeshes,
            DynamicInstances.Meshes, GpuTimer);
        commands.FinishAndSubmit(queue);
    }

    private bool WantsFineEdges(Extent3D viewport)
    {
        const u32 largestTexture = 8192;
        var hasHair = false;
        foreach (var draw in _cameraDraws.Draws) hasHair |= draw.Material.Strands > 0;
        _framesWithoutHair = hasHair ? 0 : Math.Min(_framesWithoutHair + 1, FramesToKeepFineEdges);
        return Math.Max(viewport.Width, viewport.Height) * 2 <= largestTexture && EdgeSampling switch
        {
            EdgeSampling.Fine => true,
            EdgeSampling.Normal => false,
            _ => _framesWithoutHair < FramesToKeepFineEdges,
        };
    }

    private void DrawVisibilityBufferOpaque(Queue queue, Extent3D sceneViewport)
    {
        using (var commands = CreateEncoder("Visibility_Encoder"))
        {
            CullCameraMeshlets(commands, queue, sceneViewport);
            _visibilityPipeline!.TexelsAcross = WantsFineEdges(sceneViewport) ? 2u : 1u;
            if (!_visibilityPipeline.TryBeginVisibilityPass(commands, load: false,
                    GpuTimer?.Pass(RenderPassNames.Visibility), out var pass)) return;
            using (pass) _visibilityPipeline.Draw(pass, _cameraView!, MeshletPhases.Early);
            if (TryCullHiddenMeshlets(commands, queue, _visibilityPipeline.Depth, multisampled: true) &&
                _visibilityPipeline.TryBeginVisibilityPass(commands, load: true,
                    GpuTimer?.Pass(RenderPassNames.Visibility), out var late))
            {
                using (late) _visibilityPipeline.Draw(late, _cameraView!, MeshletPhases.Late);
            }

            _visibilityPipeline.Shade(commands, queue, _cameraView!, _sunShadowPipeline!, _skyPipeline!,
                _lightShadowPipeline!, _probePipeline!, _fogPipeline!, GpuTimer);
            if (Reflections.Enabled) _visibilityPipeline.ResolveRoughness(commands, GpuTimer?.Pass(RenderPassNames.Reflections));
            commands.FinishAndSubmit(queue);
        }

        if (!_indirectLightPipeline!.TryApply(queue, IndirectLighting, _view.ViewMatrix, _view.ProjectionMatrix,
                GpuTimer, out var indirectLight)) return;

        var reflections = _reflectionPipeline!.Apply(queue, Reflections, _view.ViewMatrix, _view.ProjectionMatrix, _fogPipeline!,
            _skyPipeline!, GpuTimer);
        using (var commands = CreateEncoder("Visibility_Composite_Encoder"))
        {
            _visibilityPipeline.AddIndirectLight(commands, indirectLight, reflections, _skyPipeline!, _probePipeline!,
                GpuTimer?.Pass(RenderPassNames.IndirectComposite));
            commands.FinishAndSubmit(queue);
        }
    }

    private void DrawForwardPlusOpaque(Queue queue, Extent3D sceneViewport)
    {
        using (var commands = CreateEncoder("PBR_ForwardPlus_Prepass_Encoder"))
        {
            CullCameraMeshlets(commands, queue, sceneViewport);
            if (!_forwardPipeline!.TryBeginPrepass(commands, load: false,
                    GpuTimer?.Pass(RenderPassNames.ForwardPrepass), out var prepass)) return;
            using (prepass) _forwardPipeline.Draw(prepass, _cameraView!, MeshletPhases.Early, prepass: true);
            if (TryCullHiddenMeshlets(commands, queue) && _forwardPipeline.TryBeginPrepass(commands, load: true,
                    GpuTimer?.Pass(RenderPassNames.ForwardPrepass), out var late))
            {
                using (late) _forwardPipeline.Draw(late, _cameraView!, MeshletPhases.Late, prepass: true);
            }

            commands.FinishAndSubmit(queue);
        }

        if (!_indirectLightPipeline!.TryApply(queue, IndirectLighting, _view.ViewMatrix, _view.ProjectionMatrix,
                GpuTimer, out var indirectLight)) return;

        var reflections = _reflectionPipeline!.Apply(queue, Reflections, _view.ViewMatrix, _view.ProjectionMatrix, _fogPipeline!,
            _skyPipeline!, GpuTimer);
        using (var commands = CreateEncoder("PBR_ForwardPlus_Lit_Encoder"))
        {
            if (!_forwardPipeline.TryBeginLitPass(commands, indirectLight, reflections, _sunShadowPipeline!, _skyPipeline!,
                    _lightShadowPipeline!, _fogPipeline!, _probePipeline!, GpuTimer?.Pass(RenderPassNames.ForwardLit), out var litPass))
                return;
            using (litPass) _forwardPipeline.Draw(litPass, _cameraView!, MeshletPhases.All, prepass: false);
            commands.FinishAndSubmit(queue);
        }
    }

    private void DrawSunShadows(Queue queue)
    {
        (u32, Vector3)? sun = null;
        var lights = _sceneLights.LightData;
        for (var i = 0; i < lights.Length; i++)
        {
            if (lights[i].Type != 0) continue;
            sun = ((u32)i, new Vector3(lights[i].Position.x, lights[i].Position.y, lights[i].Position.z));
            break;
        }

        var shadows = _sunShadowPipeline!;
        var staticMeshes = _sceneRenderCollection!.Meshes;
        var drawPending = _scene.DrawPendingMeshes;
        // The deferred lighting has no shadows, so transparent meshes get none there either.
        var settings = RenderPath == RenderPath.Deferred ? SunShadows with { Enabled = false } : SunShadows;
        shadows.Prepare(queue, settings, MeshDetail.ShadowTexelError, _view.ViewMatrix, _view.ProjectionMatrix, sun, staticMeshes,
            drawPending, DynamicInstances.Meshes);
        if (shadows.CascadeCount == 0) return;

        using var commands = CreateEncoder("SunShadow_Encoder");
        for (var cascade = 0; cascade < shadows.CascadeCount; cascade++)
        {
            shadows.DrawStatic(commands, queue, cascade, staticMeshes, drawPending, GpuTimer);
            shadows.DrawGlass(commands, queue, cascade, GpuTimer);
        }

        if (DynamicInstances.Meshes.Count == 0)
        {
            shadows.UseStaticMaps();
        }
        else
        {
            for (var cascade = 0; cascade < shadows.CascadeCount; cascade++)
            {
                shadows.DrawDynamic(commands, queue, cascade, DynamicInstances.Meshes, GpuTimer);
            }
        }

        commands.FinishAndSubmit(queue);
    }

    /// <summary>
    /// What hides what is found with the depth of the picture. Seen from outside, that isn't the depth the camera sees.
    /// </summary>
    private bool CullsHidden => OcclusionCulling && !_observed;

    /// <summary>Records the culling of what <see cref="_cameraView"/> draws this frame.</summary>
    private void CullCameraMeshlets(CommandEncoder commands, Queue queue, Extent3D sceneViewport)
    {
        _cameraDraws.Build(_cullView.ViewProjectionMatrix, _cullView.Position, _sceneRenderCollection!.Meshes,
            _scene.DrawPendingMeshes, DynamicInstances.Meshes);
        var draws = _cameraView!.Draws;
        draws.Clear();
        foreach (var draw in _cameraDraws.Draws) draws.Add(draw, opaqueTextures: true);
        _meshletPipeline!.Cull(commands, queue, _cameraView, new Frustum(_cullView.ViewProjectionMatrix),
            new Vector4(_cullView.Position, 1), CameraLodScale(sceneViewport), CullsHidden ? (sceneViewport.Width, sceneViewport.Height) : null,
            draws.Batches.IsEmpty ? null : GpuTimer?.Pass(RenderPassNames.GeometryCulling));
    }

    /// <summary>
    /// Records the second look at what the early draws may have hidden, or returns false when occlusion culling is off
    /// or nothing is drawn.
    /// </summary>
    private bool TryCullHiddenMeshlets(CommandEncoder commands, Queue queue) =>
        _sceneGBuffer!.TryGetForwardPassViews(out _, out _, out _, out var depth) &&
        TryCullHiddenMeshlets(commands, queue, depth.DepthOnlyView, multisampled: false);

    private bool TryCullHiddenMeshlets(CommandEncoder commands, Queue queue, TextureView depth, bool multisampled)
    {
        if (!CullsHidden || !_cameraView!.Drawable) return false;
        _meshletPipeline!.CullHidden(commands, queue, _cameraView, depth, multisampled, _view.ViewMatrix,
            _view.ProjectionMatrix, GpuTimer);
        _depthPyramidIsCurrent = true;
        return true;
    }

    private void DrawOpaqueMeshes(Queue queue, Extent3D sceneViewport)
    {
        using var commands = CreateEncoder("PBR_GBuffer_Encoder");
        CullCameraMeshlets(commands, queue, sceneViewport);
        if (!_pbrPipeline!.TryBeginGBufferPass(commands, load: false, GpuTimer?.Pass(RenderPassNames.GBuffer),
                out var pass)) return;
        using (pass) _pbrPipeline.DrawGBuffer(pass, _cameraView!, MeshletPhases.Early);
        if (TryCullHiddenMeshlets(commands, queue) && _pbrPipeline.TryBeginGBufferPass(commands, load: true,
                GpuTimer?.Pass(RenderPassNames.GBuffer), out var late))
        {
            using (late) _pbrPipeline.DrawGBuffer(late, _cameraView!, MeshletPhases.Late);
        }


        commands.FinishAndSubmit(queue);
    }

    private void DrawTransparentMeshes(Queue queue, Extent3D sceneViewport)
    {
        using var commands = CreateEncoder("WBOIT");
        var draws = _transparentView!.Draws;
        draws.Clear();
        foreach (var draw in _cameraDraws.Transparent) draws.Add(draw, opaqueTextures: true);
        _meshletPipeline!.Cull(commands, queue, _transparentView, new Frustum(_cullView.ViewProjectionMatrix),
            new Vector4(_cullView.Position, 1), CameraLodScale(sceneViewport), _depthPyramidIsCurrent ? (sceneViewport.Width, sceneViewport.Height) : null,
            draws.Batches.IsEmpty ? null : GpuTimer?.Pass(RenderPassNames.GeometryCulling));
        _transparentPipeline!.Draw(commands, _transparentView, _sunShadowPipeline!, _skyPipeline!, _lightShadowPipeline!,
            _fogPipeline!, _probePipeline!, _reflectionPipeline!, GpuTimer?.Pass(RenderPassNames.Transparent));
        commands.FinishAndSubmit(queue);
    }

    private void DrawGizmos(Queue queue, Extent3D sceneViewport)
    {
        using var commands = CreateEncoder("Gizmo Pass Encoder");
        if (!_gizmoPipeline!.TryBeginGizmoPass(commands, GpuTimer?.Pass(RenderPassNames.Gizmos), out var pass)) return;
        using (pass)
        {
            _gizmoPipeline.ConfigureGizmoPass(pass, sceneViewport);

            foreach (var instances in _sceneRenderCollection!.GizmoMeshes)
            {
                if (!instances.InstanceInfos.IsEmpty) _gizmoPipeline.DrawGizmos(pass, instances);
            }

            foreach (var instances in DynamicInstances.GizmoMeshes)
            {
                if (!instances.InstanceInfos.IsEmpty) _gizmoPipeline.DrawGizmos(pass, instances);
            }
        }

        _debugLines.Clear();
        var cameras = new CameraViews(_cullView, _view);
        foreach (var source in _debugLineSources) source.AddLines(_debugLines, cameras);
        if (_observed) _debugLines.AddFrustum(_cullView, 100, new Vector4(1, 1, 1, 0.8f));
        _debugLinePipeline!.Draw(commands, queue, _debugLines, _view, sceneViewport);

        commands.FinishAndSubmit(queue);
    }

    private CommandEncoder CreateEncoder(string label) =>
        _loader.Gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor { Label = label });

    [TraceInterception]
    public VirtualFramebuffer.ColorTargetView? Render(UpdateInfo info, RenderTarget target, u32 width, u32 height,
        bool isSceneViewHovered)
    {
        _camera.SetInputEnabled(isSceneViewHovered);

        if (_sceneGBuffer is null || _finalSceneTexture is null)
        {
            _logger.LogError("Scene Buffers not created");
            return null;
        }


        _sceneGBuffer.EnsureSize(width, height);
        _finalSceneTexture.EnsureSize(width, height);

        CreatePipelines();
        if (_samplingPipeline.TryReadResult() is { } pixelRead)
            PixelReadResult = pixelRead;

        if (!_sceneGBuffer.TryGetCompositorOutputView(out var emissive, out var objectAndInstanceId, out var accum,
                out var reveal, out var overlay, out var depth) ||
            !_finalSceneTexture.TryGetTargets(out var colorOutput))
        {
            _logger.LogError("Failed to get scene buffer views");
            return null;
        }

        var queue = target.Queue;
        Render(info, target, new Extent3D(width, height, 1));

        if (PixelReadRequest is { x: > 0, y: >= 0 } request && request.x < width && request.y < height)
            _samplingPipeline.DispatchPixelRead(queue, request, depth.DepthOnlyView, objectAndInstanceId.View);

        if (!Matrix4x4.Invert(_view.ProjectionMatrix, out var invViewProjection))
        {
            _logger.LogError("Failed to invert projection matrix");
            return null;
        }

        if (!Matrix4x4.Invert(_view.ViewMatrix, out var invView))
        {
            _logger.LogError("Failed to invert view matrix");
            return null;
        }

        if (RenderPath == RenderPath.Deferred)
        {
            ApplyDeferredLighting(queue, invViewProjection, invView);
            using var solidCommands = CreateEncoder("Particles_Solid_Encoder");
            _particlePipeline!.DrawSolid(solidCommands, Particles);
            solidCommands.FinishAndSubmit(queue);
        }

        _exposurePipeline.Prepare(queue, AutoExposure, ColorGrading.Exposure);
        using (var commands = CreateEncoder("Post_Encoder"))
        {
            var sampleDepths = RenderPath switch
            {
                RenderPath.ForwardPlus => _forwardPipeline!.MultisampledDepth,
                RenderPath.VisibilityBuffer => _visibilityPipeline!.Depth,
                _ => null,
            };
            var merged = _sceneMergePipeline.Apply(commands, queue, SkyBackground(), _skyPipeline!, _fogPipeline,
                _exposurePipeline.State, emissive.View, accum.View, reveal.View, depth.DepthOnlyView, sampleDepths,
                _particlePipeline.ParticleLightView, _particlePipeline.HasActiveLight, width, height,
                GpuTimer?.Pass(RenderPassNames.SceneMerge));
            _exposurePipeline.Adjust(commands, queue, merged, width, height, AutoExposure, ColorGrading.Exposure,
                info.DeltaTime, AutoExposure.Enabled ? GpuTimer?.Pass(RenderPassNames.Exposure) : null);
            if (DepthOfField.Enabled)
                merged = _defocusPipeline.Apply(commands, queue, DepthOfField, _view.ProjectionMatrix, merged, depth.DepthOnlyView, width, height,
                    info.DeltaTime, GpuTimer);
            var blurred = merged;
            if (Bloom.Enabled && Bloom.Strength > 0)
            {
                var blur = new BlurSettings(Bloom.EffectiveLevels(height), Bloom.Spread, Bloom.Damping, Bloom.Threshold,
                    Bloom.Knee);
                blurred = _bloomBlur.Apply(commands, queue, merged, width, height, blur, GpuTimer, RenderPassNames.Bloom);
            }

            _compositorPipeline.Apply(commands, queue, ColorGrading, CameraLook, info.TotalTime, Bloom.Enabled ? Bloom.Strength : 0, merged,
                blurred, _bloomBlur.Sampler, overlay.View, colorOutput.View, GpuTimer?.Pass(RenderPassNames.Compositor));
            commands.FinishAndSubmit(queue);
        }

        if (ReadExposure) _exposurePipeline.Read(queue);
        _particlePipeline.ReadStats(queue, Particles);

        return colorOutput;
    }

    private SceneMergeShader.Uniforms SkyBackground()
    {
        var (forward, right, up) = _view.Rays;
        var sunRadius = f32.DegreesToRadians(SunShadows.SunAngle) / 2f;
        return new SceneMergeShader.Uniforms
        {
            ForwardRef = new Vector4(forward, 0),
            RightRef = new Vector4(right, 0),
            UpRef = new Vector4(up, 0),
            ToSunRef = Sun.ToSun,
            SunRadius = sunRadius,
            SunRadianceRef = sunRadius > 0 ? _shiningSun.Color / (MathF.PI * sunRadius * sunRadius) : Vector3.Zero,
            SkyEnabled = SkyLight.Enabled ? 1u : 0u,
            // A perspective projection maps a view depth d to M43 / d - M33.
            DepthScale = _view.ProjectionMatrix.M43,
            DepthOffset = _view.ProjectionMatrix.M33,
        };
    }

    private void ApplyDeferredLighting(Queue queue, Matrix4x4 invViewProjection, Matrix4x4 invView)
    {
        _pbrPipeline!.WriteDeferredSceneUniforms(queue, new PbrDeferredLightingShader.SceneUniforms
        {
            InverseProjectionRef = invViewProjection,
            InverseViewRef = invView,
            CameraPositionWorldRef = _view.Position,
            LightCount = _totalLightCount,
            AmbientColorRef = AmbientColor,
        });

        _pbrPipeline.ApplyDeferredLighting(queue, _lightsBuffer.Ensure(0), _totalLightCount, _skyPipeline!,
            _probePipeline!, GpuTimer?.Pass(RenderPassNames.DeferredLighting));
    }

    public void Teardown()
    {
        _sceneGBuffer?.Release();
        _finalSceneTexture?.Release();

        DynamicInstances.Dispose();

        _cameraCounter?.Dispose();
        _cameraView?.Dispose();
        _transparentView?.Dispose();
        _meshletPipeline?.Dispose();
        _fogPipeline?.Dispose();
        _sceneMergePipeline?.Dispose();
        _exposurePipeline?.Dispose();
        _defocusPipeline?.Dispose();
        _bloomBlur?.Dispose();
        _compositorPipeline?.Dispose();
        _pbrPipeline?.Dispose();
        _visibilityPipeline?.Dispose();
        _forwardPipeline?.Dispose();
        _indirectLightPipeline?.Dispose();
        _reflectionPipeline?.Dispose();
        _sunShadowPipeline?.Dispose();
        _lightShadowPipeline?.Dispose();
        _samplingPipeline?.Dispose();
        _transparentPipeline?.Dispose();
        _particlePipeline?.Dispose();
        _skyPipeline?.Dispose();
        _skinningPipeline?.Dispose();
        _probePipeline?.Dispose();
        _gizmoPipeline?.Dispose();

        _lightsBuffer.Dispose();

        _sceneGBuffer = null;
        _finalSceneTexture = null;
        _cameraCounter = null;
        _cameraView = null;
        _transparentView = null;
        _meshletPipeline = null;
        _fogPipeline = null;
        _sceneMergePipeline = null;
        _exposurePipeline = null;
        _defocusPipeline = null;
        _bloomBlur = null;
        _compositorPipeline = null;
        _pbrPipeline = null;
        _visibilityPipeline = null;
        _forwardPipeline = null;
        _indirectLightPipeline = null;
        _reflectionPipeline = null;
        _sunShadowPipeline = null;
        _lightShadowPipeline = null;
        _samplingPipeline = null;
        _transparentPipeline = null;
        _particlePipeline = null;
        _skyPipeline = null;
        _skinningPipeline = null;
        _probePipeline = null;
        _gizmoPipeline = null;
        _debugLinePipeline?.Dispose();
        _debugLinePipeline = null;
        _lightsBuffer = null!;
    }
}
