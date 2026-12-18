using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Client.Renderer.Culling;
using Client.Renderer.Instancing;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Pipelines;
using Client.Renderer.Profiling;
using Client.Renderer.Resources;
using Client.Renderer.VirtualFramebuffers;
using Client.WebGpu;
using Client.Wgsl;
using Common.Ecs;
using Common.Systems;
using GlmSharp;
using Interception;
using WebGpuSharp;

namespace Client.Renderer.Renderers;

public class Instanced3dDeferredRenderer(
    ILogger<Instanced3dDeferredRenderer> logger,
    IShaderManager shaderManager,
    ResourceManager loader,
    ICamera camera,
    Scene scene,
    IRenderableInstanceCollectionBuilder renderBuilder,
    NClientEcsWorld world)
{
    private readonly ILogger<Instanced3dDeferredRenderer> _logger = logger;
    private readonly IShaderManager _shaderManager = shaderManager;
    private readonly ResourceManager _loader = loader;
    private readonly Scene _scene = scene;
    private readonly IRenderableInstanceCollectionBuilder _renderBuilder = renderBuilder;
    private readonly NClientEcsWorld _world = world;
    private readonly ICamera _camera = camera;

    internal readonly RenderableInstanceCollection DynamicInstances = new();
    private RenderableInstanceCollection? _sceneRenderCollection;

    private GBuffer? _sceneGBuffer;
    private RenderTexture? _finalSceneTexture;
    private SceneLights _sceneLights = null!;
    private AjivaBuffer<PbrDeferredLightingShader.LightData> _lightsBuffer = null!;

    public ref bool Enabled => ref _enabled;
    public uvec2 PixelReadRequest { get; set; }
    public ObjectSamplingShader.Result? PixelReadResult;

    private CompositorPipeline? _compositorPipeline;
    private PbrPipeline? _pbrPipeline;
    private ForwardPlusPipeline? _forwardPipeline;
    private IndirectLightPipeline? _indirectLightPipeline;
    private SunShadowPipeline? _sunShadowPipeline;
    private readonly ViewDrawList _cameraDraws = new();
    private PixelSamplingPipeline? _samplingPipeline;
    private WboitPipeline? _transparentPipeline;
    private GizmoPipeline? _gizmoPipeline;
    private bool _enabled = true;
    internal GizmoShader.SceneUniform GizmoUniform = new() { GizmoPixelSize = 5f };

    /// <summary>How the lit scene is turned into screen colors; read every frame.</summary>
    public ColorGrading ColorGrading { get; set; } = new();

    /// <summary>How opaque meshes are lit; read every frame.</summary>
    public RenderPath RenderPath { get; set; } = RenderPath.ForwardPlus;

    /// <summary>Screen-space ambient occlusion and indirect light, Forward+ only; read every frame.</summary>
    public IndirectLighting IndirectLighting { get; set; } = new();

    /// <summary>Shadows of the first directional light, Forward+ only; read every frame.</summary>
    public SunShadows SunShadows { get; set; } = new();

    /// <summary>Opaque draws the Forward+ camera passes made in the last frame, and those outside the view.</summary>
    public (i32 Drawn, i32 Culled) CameraDraws => (_cameraDraws.Draws.Count, _cameraDraws.Culled);

    /// <summary>What each shadow cascade did in the last frame; empty while shadows are off.</summary>
    public ReadOnlySpan<ShadowCascadeStats> SunShadowStats =>
        _sunShadowPipeline is { } shadows ? shadows.Stats : default;

    /// <summary>
    /// When set, every frame marks its passes on it (<see cref="GpuTimer.Begin"/> and <see cref="GpuTimer.Mark"/>);
    /// the caller reads the spans after the frame. The renderer doesn't own it.
    /// </summary>
    public GpuTimer? GpuTimer { get; set; }

    /// <summary>
    /// Linear light arriving from every direction alike; read every frame.
    /// PROTOTYPE: until image-based lighting replaces it.
    /// </summary>
    public Vector3 AmbientColor { get; set; } = new(0.2f);

    public void Initiallize()
    {
        _camera.Attach();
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
        _lightsBuffer = _loader.CreateBuffer(BufferUsage.Storage | BufferUsage.CopyDst, _sceneLights.LightData,
            "LightBuffer");

        CreatePipelines();

        _logger.LogDebug("Done");
    }

    [TraceInterception]
    [MemberNotNull(nameof(_compositorPipeline), nameof(_pbrPipeline), nameof(_forwardPipeline),
        nameof(_samplingPipeline), nameof(_transparentPipeline), nameof(_gizmoPipeline),
        nameof(_indirectLightPipeline), nameof(_sunShadowPipeline))]
    private void CreatePipelines()
    {
        var wboitAccum = _shaderManager.GetCurrentShader<IWboitAccumShader>();
        var compositor = _shaderManager.GetCurrentShader<ICompositorShader>();
        var pbrDeferred = _shaderManager.GetCurrentShader<IPbrDeferredLightingShader>();
        var pbrGBuffer = _shaderManager.GetCurrentShader<IPbrGBufferShader>();
        var objectSamplingShader = _shaderManager.GetCurrentShader<IObjectSamplingShader>();
        var gizmoShader = _shaderManager.GetCurrentShader<IGizmoShader>();
        var pbrForward = _shaderManager.GetCurrentShader<IPbrForwardShader>();
        var clusterCulling = _shaderManager.GetCurrentShader<IClusterLightCullingShader>();
        var depthPrepass = _shaderManager.GetCurrentShader<IPbrDepthPrepassShader>();
        var visibilityBitmask = _shaderManager.GetCurrentShader<IVisibilityBitmaskShader>();
        var indirectDenoise = _shaderManager.GetCurrentShader<IIndirectDenoiseShader>();
        var shadowDepth = _shaderManager.GetCurrentShader<IShadowDepthShader>();

        var materialLayoutsChanged = false;
        if (_pbrPipeline?.IsUpToDate(pbrGBuffer, pbrDeferred) != true)
        {
            _pbrPipeline?.Dispose();
            _pbrPipeline = PbrPipeline.Create(_loader, pbrGBuffer, pbrDeferred, _sceneGBuffer!);
            materialLayoutsChanged = true;
        }

        if (materialLayoutsChanged || _forwardPipeline?.IsUpToDate(pbrForward, depthPrepass, clusterCulling) != true)
        {
            _forwardPipeline?.Dispose();
            _forwardPipeline = new ForwardPlusPipeline(_loader, pbrForward, depthPrepass, clusterCulling, _pbrPipeline,
                _sceneGBuffer!);
        }

        if (materialLayoutsChanged || _sunShadowPipeline?.IsUpToDate(shadowDepth) != true)
        {
            _sunShadowPipeline?.Dispose();
            _sunShadowPipeline = new SunShadowPipeline(_loader, shadowDepth, _pbrPipeline,
                pbrForward.GetVertexBufferLayout(VertexStepMode.Vertex, VertexStepMode.Instance));
        }

        if (_indirectLightPipeline?.IsUpToDate(visibilityBitmask, indirectDenoise) != true)
        {
            _indirectLightPipeline?.Dispose();
            _indirectLightPipeline = new IndirectLightPipeline(_loader, visibilityBitmask, indirectDenoise,
                _sceneGBuffer!);
        }

        if (_compositorPipeline?.IsUpToDate(compositor) != true)
        {
            _compositorPipeline?.Dispose();
            _compositorPipeline = CompositorPipeline.Create(_loader, compositor, _finalSceneTexture!.ColorFormat);
        }

        if (_samplingPipeline?.IsUpToDate(objectSamplingShader) != true)
        {
            _samplingPipeline?.Dispose();
            _samplingPipeline = PixelSamplingPipeline.Create(_loader, objectSamplingShader);
        }

        if (_transparentPipeline?.IsUpToDate(wboitAccum) != true)
        {
            _transparentPipeline?.Dispose();
            _transparentPipeline = WboitPipeline.Create(_loader, wboitAccum,
                _sceneGBuffer!);
        }

        if (_gizmoPipeline?.IsUpToDate(gizmoShader) != true)
        {
            _gizmoPipeline?.Dispose();
            _gizmoPipeline = GizmoPipeline.Create(_loader, gizmoShader, _sceneGBuffer!);
        }
    }

    public void Update(UpdateInfo info)
    {
        _sceneLights.Animate(info.DeltaTime);
    }

    [TraceInterception]
    public void Render(UpdateInfo info, RenderTarget target, Extent3D sceneViewport)
    {
        UniformUpdate(info, target, sceneViewport);

        _renderBuilder.PrepareDrawEntities(DynamicInstances);

        _renderBuilder.UpdateDrawEntities(info, DynamicInstances);

        UpdateScene(target.Queue, DynamicInstances);

        GpuTimer?.Begin(target.Queue);
        if (RenderPath == RenderPath.ForwardPlus)
        {
            DrawForwardPlusOpaque(info, target.Queue, sceneViewport);
        }
        else
        {
            DrawOpaqueMeshes(target.Queue);
            GpuTimer?.Mark(target.Queue, RenderPassNames.GBuffer);
        }

        DrawTransparentMeshes(target.Queue, sceneViewport);
        GpuTimer?.Mark(target.Queue, RenderPassNames.Transparent);
        DrawGizmos(target.Queue, sceneViewport);
        GpuTimer?.Mark(target.Queue, RenderPassNames.Gizmos);
    }


    [TraceInterception]
    internal void UniformUpdate(UpdateInfo info, RenderTarget target, Extent3D sceneViewport)
    {
        _camera.AspectRatio = sceneViewport.Width / (f32)sceneViewport.Height;
        _pbrPipeline!.WriteGBufferSceneUniforms(target.Queue, new PbrGBufferShader.SceneUniform
        {
            ViewRef = _camera.ViewMatrix,
            ProjectionRef = _camera.ProjectionMatrix,
            CameraPositionRef = _camera.Position,
            Time = info.TotalTime
        });
        _transparentPipeline!.WriteUniformBuffer(target.Queue, new WboitAccumShader.SceneUniform
        {
            ViewProjectionRef = _camera.ViewProjectionMatrix,
            CameraPositionRef = _camera.Position,
            Time = info.TotalTime
        });

        GizmoUniform.ViewRef = _camera.ViewMatrix;
        GizmoUniform.ProjectionRef = _camera.ProjectionMatrix;
        GizmoUniform.CameraPositionRef = _camera.Position;
        GizmoUniform.Time = info.TotalTime;
        GizmoUniform.ObjectId = u32.MaxValue;
        GizmoUniform.ViewportSize = new vec2(sceneViewport.Width, sceneViewport.Height);

        _gizmoPipeline!.WriteSceneUniforms(target.Queue, GizmoUniform);

        if (_sceneRenderCollection != _scene.RenderableInstances || _sceneRenderCollection == null)
        {
            _sceneRenderCollection = _scene.RenderableInstances;
            foreach (var buffer in _scene.RenderableInstances.OpaqueMeshes)
            {
                buffer.CreateAndWriteBuffers(target.Queue, _loader);
                _pbrPipeline.RecreateMaterialBindGroup(buffer);
            }

            foreach (var buffer in _scene.RenderableInstances.TransparentMeshes)
            {
                buffer.CreateAndWriteBuffers(target.Queue, _loader);
                _transparentPipeline.RecreateBindGroup(buffer);
            }

            foreach (var buffer in _scene.RenderableInstances.GizmoMeshes)
            {
                buffer.CreateAndWriteBuffers(target.Queue, _loader);
            }
        }
    }


    [TraceInterception]
    private void UpdateScene(Queue queue, RenderableInstanceCollection dynamicInstances)
    {
        foreach (var buffer in dynamicInstances.OpaqueMeshes)
        {
            buffer.CreateAndWriteBuffers(queue, _loader);
            _pbrPipeline!.RecreateMaterialBindGroup(buffer);
        }

        foreach (var buffer in dynamicInstances.TransparentMeshes)
        {
            buffer.CreateAndWriteBuffers(queue, _loader);
            _transparentPipeline!.RecreateBindGroup(buffer);
        }

        foreach (var buffer in _scene.RenderableInstances.GizmoMeshes)
        {
            buffer.CreateAndWriteBuffers(queue, _loader);
        }

        _lightsBuffer.QueuedWrite(_sceneLights.LightData, queue);
    }

    private void DrawForwardPlusOpaque(UpdateInfo info, Queue queue, Extent3D sceneViewport)
    {
        _forwardPipeline!.CullLights(queue, _camera.ViewMatrix, _camera.ProjectionMatrix, _camera.Position,
            info.TotalTime, AmbientColor, sceneViewport, _lightsBuffer.Buffer, _sceneLights.LightCount);
        GpuTimer?.Mark(queue, RenderPassNames.LightCulling);

        DrawSunShadows(queue);
        GpuTimer?.Mark(queue, RenderPassNames.SunShadows);

        _cameraDraws.Build(_camera.ViewProjectionMatrix, _camera.Position, _sceneRenderCollection!.OpaqueMeshes,
            _scene.DrawPendingMeshes, DynamicInstances.OpaqueMeshes);
        using (var commands = CreateEncoder("PBR_ForwardPlus_Prepass_Encoder"))
        {
            if (!_forwardPipeline.TryBeginPrepass(commands, out var prepass)) return;
            using (prepass) DrawForwardMeshes(prepass, prepass: true);
            commands.FinishAndSubmit(queue);
        }

        GpuTimer?.Mark(queue, RenderPassNames.ForwardPrepass);

        if (!_indirectLightPipeline!.TryApply(queue, IndirectLighting, _camera.ViewMatrix, _camera.ProjectionMatrix,
                out var indirectLight)) return;
        GpuTimer?.Mark(queue, IndirectLighting.Enabled ? RenderPassNames.IndirectLight : RenderPassNames.IndirectLightOff);

        using (var commands = CreateEncoder("PBR_ForwardPlus_Lit_Encoder"))
        {
            if (!_forwardPipeline.TryBeginLitPass(commands, indirectLight, _sunShadowPipeline!, out var litPass))
                return;
            using (litPass) DrawForwardMeshes(litPass, prepass: false);
            commands.FinishAndSubmit(queue);
        }

        GpuTimer?.Mark(queue, RenderPassNames.ForwardLit);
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
        var staticMeshes = _sceneRenderCollection!.OpaqueMeshes;
        var drawPending = _scene.DrawPendingMeshes;
        shadows.Prepare(queue, SunShadows, _camera.ViewMatrix, _camera.ProjectionMatrix, sun,
            SunShadowPipeline.StaticSignature(staticMeshes, drawPending));
        if (shadows.CascadeCount == 0) return;

        using var commands = CreateEncoder("SunShadow_Encoder");
        for (var cascade = 0; cascade < shadows.CascadeCount; cascade++)
        {
            if (!shadows.TryBeginStaticPass(commands, cascade, out var pass)) continue;
            using (pass)
            {
                foreach (var meshBuffer in staticMeshes)
                {
                    if (meshBuffer.MeshPending && !drawPending) continue;
                    _pbrPipeline!.RecreateMaterialBindGroup(meshBuffer);
                    shadows.DrawMesh(pass, cascade, meshBuffer);
                }
            }
        }

        if (DynamicInstances.OpaqueMeshes.Count == 0)
        {
            shadows.UseStaticMaps();
        }
        else
        {
            for (var cascade = 0; cascade < shadows.CascadeCount; cascade++)
            {
                using var pass = shadows.BeginDynamicPass(commands, cascade);
                foreach (var meshBuffer in DynamicInstances.OpaqueMeshes)
                {
                    _pbrPipeline!.RecreateMaterialBindGroup(meshBuffer);
                    shadows.DrawMesh(pass, cascade, meshBuffer);
                }
            }
        }

        commands.FinishAndSubmit(queue);
    }

    /// <summary>Draws this frame's <see cref="_cameraDraws"/> into a Forward+ pass.</summary>
    private void DrawForwardMeshes(RenderPassEncoder pass, bool prepass)
    {
        foreach (var meshBuffer in _cameraDraws.Draws)
        {
            _pbrPipeline!.RecreateMaterialBindGroup(meshBuffer);
            _forwardPipeline!.DrawMesh(pass, meshBuffer, prepass);
        }
    }

    private void DrawOpaqueMeshes(Queue queue)
    {
        using var commands = CreateEncoder("PBR_GBuffer_Encoder");
        if (!_pbrPipeline!.TryBeginGBufferPass(commands, out var pass)) return;
        using (pass)
        {
            _pbrPipeline.ConfigureGBufferPass(pass);

            var drawPending = _scene.DrawPendingMeshes;
            foreach (var meshBuffer in _sceneRenderCollection!.OpaqueMeshes)
            {
                if (meshBuffer.MeshPending && !drawPending) continue;
                _pbrPipeline.DrawMesh(pass, meshBuffer);
            }

            foreach (var meshBuffer1 in DynamicInstances.OpaqueMeshes)
            {
                _pbrPipeline.DrawMesh(pass, meshBuffer1);
            }
        }

        commands.FinishAndSubmit(queue);
    }

    private void DrawTransparentMeshes(Queue queue, Extent3D sceneViewport)
    {
        using var commands = CreateEncoder("WBOIT");
        if (!_transparentPipeline!.TryBeginRenderPass(commands, out var pass)) return;
        using (pass)
        {
            _transparentPipeline.ConfigureRenderPass(pass, sceneViewport);

            foreach (var instances in _sceneRenderCollection!.TransparentMeshes)
            {
                _transparentPipeline.DrawMesh(pass, instances);
            }

            foreach (var instances in DynamicInstances.TransparentMeshes)
            {
                _transparentPipeline.DrawMesh(pass, instances);
            }
        }

        commands.FinishAndSubmit(queue);
    }

    private void DrawGizmos(Queue queue, Extent3D sceneViewport)
    {
        using var commands = CreateEncoder("Gizmo Pass Encoder");
        if (!_gizmoPipeline!.TryBeginGizmoPass(commands, out var pass)) return;
        using (pass)
        {
            _gizmoPipeline.ConfigureGizmoPass(pass, sceneViewport);

            foreach (var instances in _sceneRenderCollection!.GizmoMeshes)
            {
                _gizmoPipeline.DrawGizmos(pass, instances);
            }

            foreach (var instances in DynamicInstances.GizmoMeshes)
            {
                _gizmoPipeline.DrawGizmos(pass, instances);
            }
        }

        commands.FinishAndSubmit(queue);
    }

    private CommandEncoder CreateEncoder(string label) =>
        _loader.Gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor { Label = label });

    [TraceInterception]
    public VirtualFramebuffer.ColorTargetView? Render(UpdateInfo info, RenderTarget target, u32 width, u32 height,
        bool isSceneViewHovered)
    {
        if (_camera is FreeCamera freeCamera)
        {
            freeCamera.SetInputEnabled(isSceneViewHovered);
        }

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

        if (!Matrix4x4.Invert(_camera.ProjectionMatrix, out var invViewProjection))
        {
            _logger.LogError("Failed to invert projection matrix");
            return null;
        }

        if (!Matrix4x4.Invert(_camera.ViewMatrix, out var invView))
        {
            _logger.LogError("Failed to invert view matrix");
            return null;
        }

        if (RenderPath == RenderPath.Deferred)
        {
            ApplyDeferredLighting(queue, invViewProjection, invView);
            GpuTimer?.Mark(queue, RenderPassNames.DeferredLighting);
        }

        _compositorPipeline.Apply(queue, ColorGrading, emissive.View, colorOutput.View, accum.View, reveal.View,
            overlay.View);
        GpuTimer?.Mark(queue, RenderPassNames.Compositor);

        return colorOutput;
    }

    private void ApplyDeferredLighting(Queue queue, Matrix4x4 invViewProjection, Matrix4x4 invView)
    {
        _pbrPipeline!.WriteDeferredSceneUniforms(queue, new PbrDeferredLightingShader.SceneUniforms
        {
            InverseProjectionRef = invViewProjection,
            InverseViewRef = invView,
            CameraPositionWorldRef = _camera.Position,
            LightCount = _sceneLights.LightCount,
            AmbientColorRef = AmbientColor,
            IblIntensity = 1f,
        });

        _pbrPipeline.ApplyDeferredLighting(queue, _lightsBuffer.Buffer, _sceneLights.LightCount);
    }

    public void Teardown()
    {
        _sceneGBuffer?.Release();
        _finalSceneTexture?.Release();

        DynamicInstances.Dispose();

        _compositorPipeline?.Dispose();
        _pbrPipeline?.Dispose();
        _forwardPipeline?.Dispose();
        _indirectLightPipeline?.Dispose();
        _sunShadowPipeline?.Dispose();
        _samplingPipeline?.Dispose();
        _transparentPipeline?.Dispose();
        _gizmoPipeline?.Dispose();

        _lightsBuffer.Dispose();

        _sceneGBuffer = null;
        _finalSceneTexture = null;
        _compositorPipeline = null;
        _pbrPipeline = null;
        _forwardPipeline = null;
        _samplingPipeline = null;
        _transparentPipeline = null;
        _gizmoPipeline = null;
        _lightsBuffer = null!;
    }
}
