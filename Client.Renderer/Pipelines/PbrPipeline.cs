using System.Runtime.InteropServices;
using Client.Renderer.Culling;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Resources;
using Client.Renderer.VirtualFramebuffers;
using Client.Wgsl;
using Client.WebGpu;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Client.Renderer.Pipelines;

public class PbrPipeline : IDisposable
{
    private readonly ResourceManager _loader;
    private readonly GBuffer _gBuffer;
    private readonly IPbrGBufferShader _gBufferShader;
    private readonly IPbrDeferredLightingShader _deferredShader;

    private readonly RenderPipeline _gBufferPipeline;
    private readonly RenderPipeline _gBufferDoubleSidedPipeline; // Same, without back-face culling
    private readonly Func<MeshletBucket, RenderPipeline> _gBufferPipelineFor;
    private readonly RenderPipeline _deferredLightingPipeline;
    private readonly BindGroupLayout _gBufferSceneLayout; // Group 0 (GBuffer Pass)
    private readonly BindGroupLayout _gBufferMaterialLayout; // Group 1 (GBuffer Pass - Scene buffers)
    private readonly BindGroupLayout _gBufferTextureLayout; // Group 2 (GBuffer Pass - Textures)
    private readonly BindGroupLayout _deferredSceneLayout; // Group 0 (Deferred Pass)
    private readonly BindGroupLayout _deferredTextureLayout; // Group 1 (Deferred Pass - GBuffer Textures)
    private readonly Sampler _materialSampler; // Linear/Aniso for materials
    private readonly MaterialTextureSets _textureSets;

    /// <summary>Group 1, and the buffers it was made on: those are replaced when they grow.</summary>
    private (SceneDataBuffers Buffers, BindGroup BindGroup)? _sceneData;

    private readonly record struct SceneDataBuffers(Buffer Materials, Buffer Instances, Buffer VisibleMeshlets,
        Buffer MeshletData, Buffer Vertices);

    private readonly AjivaBuffer<PbrGBufferShader.SceneUniform> _gBufferSceneUniformBuffer;
    private readonly AjivaBuffer<PbrDeferredLightingShader.SceneUniforms> _deferredSceneUniformBuffer;

    private readonly BindGroup _gBufferSceneBindGroup; // Group 0 (GBuffer)
    private BindGroup? _deferredSceneBindGroup; // Group 0 (Deferred) - Updated per frame
    private BindGroup? _deferredTextureBindGroup; // Group 1 (Deferred) - Updated per frame


    private PbrPipeline(
        ResourceManager loader, GBuffer gBuffer, IPbrGBufferShader gBufferShader,
        IPbrDeferredLightingShader deferredShader, RenderPipeline gBufferPipeline,
        RenderPipeline gBufferDoubleSidedPipeline, RenderPipeline deferredLightingPipeline, BindGroupLayout gBufferSceneLayout,
        BindGroupLayout gBufferMaterialLayout, BindGroupLayout gBufferTextureLayout,
        BindGroupLayout deferredSceneLayout, BindGroupLayout deferredTextureLayout, Sampler materialSampler,
        AjivaBuffer<PbrGBufferShader.SceneUniform> gBufferSceneUniformBuffer,
        AjivaBuffer<PbrDeferredLightingShader.SceneUniforms> deferredSceneUniformBuffer,
        BindGroup gBufferSceneBindGroup)
    {
        _loader = loader;
        _gBuffer = gBuffer;
        _gBufferShader = gBufferShader;
        _deferredShader = deferredShader;
        _gBufferPipeline = gBufferPipeline;
        _gBufferDoubleSidedPipeline = gBufferDoubleSidedPipeline;
        _gBufferPipelineFor = bucket => bucket.DoubleSided ? gBufferDoubleSidedPipeline : gBufferPipeline;
        _deferredLightingPipeline = deferredLightingPipeline;
        _gBufferSceneLayout = gBufferSceneLayout;
        _gBufferMaterialLayout = gBufferMaterialLayout;
        _gBufferTextureLayout = gBufferTextureLayout;
        _deferredSceneLayout = deferredSceneLayout;
        _deferredTextureLayout = deferredTextureLayout;
        _materialSampler = materialSampler;
        _textureSets = new MaterialTextureSets(loader, views => gBufferShader.CreateBindGroup2(loader.Gpu.Device,
            gBufferTextureLayout, materialSampler, views.BaseColor, views.Normal, views.MetallicRoughness,
            views.Emissive, views.Occlusion));
        _gBufferSceneUniformBuffer = gBufferSceneUniformBuffer;
        _deferredSceneUniformBuffer = deferredSceneUniformBuffer;
        _gBufferSceneBindGroup = gBufferSceneBindGroup;
    }

    public static PbrPipeline Create(ResourceManager loader, IPbrGBufferShader gBufferShader,
        IPbrDeferredLightingShader deferredShader, GBuffer gBuffer)
    {
        var device = loader.Gpu.Device;

        var gBufferSceneLayout = gBufferShader.CreateBindGroupLayout0(device);
        // Group 1 (scene buffers) is shared across vertex, fragment (VisibilityResolve) and compute (PbrMaterial).
        var gBufferMaterialLayout = gBufferShader.CreateBindGroupLayout1(device,
            extraVisibility: ShaderStage.Vertex | ShaderStage.Fragment | ShaderStage.Compute);
        // Group 2 (material textures) is shared with PbrMaterialShader (compute).
        var gBufferTextureLayout = gBufferShader.CreateBindGroupLayout2(device,
            extraVisibility: ShaderStage.Compute);
        using var gBufferPipelineLayout =
            gBufferShader.CreatePipelineLayout(device, gBufferSceneLayout, gBufferMaterialLayout, gBufferTextureLayout);

        var deferredSceneLayout = deferredShader.CreateBindGroupLayout0(device, lightsBufferMinSize: 0,
            probesBufferMinSize: 0);
        var deferredTextureLayout = deferredShader.CreateBindGroupLayout1(device);
        using var deferredPipelineLayout =
            deferredShader.CreatePipelineLayout(device, deferredSceneLayout, deferredTextureLayout);

        var materialSampler = device.CreateSampler(new SamplerDescriptor
        {
            Label = "PBR Material Sampler",
            AddressModeU = AddressMode.Repeat,
            AddressModeV = AddressMode.Repeat,
            AddressModeW = AddressMode.ClampToEdge,
            MagFilter = FilterMode.Linear,
            MinFilter = FilterMode.Linear,
            MipmapFilter = MipmapFilterMode.Linear, // Consider Anisotropy
            LodMinClamp = 0,
            LodMaxClamp = 16,
        }) ?? throw new InvalidOperationException("Dawn could not create the PBR material sampler.");

        var gBufferSceneUniformBuffer = loader.CreateBuffer<PbrGBufferShader.SceneUniform>(
            BufferUsage.Uniform | BufferUsage.CopyDst, 1, "PBR GBuffer Scene Uniforms");
        var deferredSceneUniformBuffer = loader.CreateBuffer<PbrDeferredLightingShader.SceneUniforms>(
            BufferUsage.Uniform | BufferUsage.CopyDst, 1, "PBR Deferred Scene Uniforms");

        var gBufferSceneBindGroup =
            gBufferShader.CreateBindGroup0(device, gBufferSceneLayout, gBufferSceneUniformBuffer.Buffer);

        using var gBufferModule = gBufferShader.CreateShaderModule(device);
        using var deferredModule = deferredShader.CreateShaderModule(device);

        var gBufferPipeline = CreateGBufferPipeline("PBR_GBufferPipeline", CullMode.Back);
        var gBufferDoubleSidedPipeline = CreateGBufferPipeline("PBR_GBufferPipeline_DoubleSided", CullMode.None);

        RenderPipeline CreateGBufferPipeline(string label, CullMode cullMode) => device.CreateRenderPipelineSync(new RenderPipelineDescriptor
        {
            Label = label,
            Layout = gBufferPipelineLayout,
            Vertex = new VertexState
            {
                Module = gBufferModule,
                EntryPoint = gBufferShader.VertexEntryPoint,
            },
            Primitive = new PrimitiveState
            {
                Topology = PrimitiveTopology.TriangleList,
                FrontFace = FrontFace.CCW,
                CullMode = cullMode
            },
            DepthStencil = new DepthStencilState
            {
                Format = gBuffer.DepthStencilFormat,
                DepthCompare = CompareFunction.GreaterEqual,
                DepthWriteEnabled = OptionalBool.True,
                StencilFront = new StencilFaceState { Compare = CompareFunction.Always }, // Configure stencil if needed
                StencilBack = new StencilFaceState { Compare = CompareFunction.Always }
            },
            Fragment = new FragmentState
            {
                Module = gBufferModule,
                EntryPoint = gBufferShader.FragmentEntryPoint,
                // Define G-Buffer outputs using formats from the GBuffer object
                Targets = gBufferShader.ColorTarget(
                    baseColorAlpha: Opaque(gBuffer.BaseColorAlphaFormat),
                    worldNormal: Opaque(gBuffer.WorldNormalFormat),
                    metallicRoughnessAO: Opaque(gBuffer.MetallicRoughnessAoFormat),
                    emissive: Opaque(gBuffer.EmissiveFormat),
                    objectAndInstanceId: Opaque(gBuffer.ObjectAndInstanceIdFormat)
                ),
            }
        });

        var deferredLightingPipeline = device.CreateRenderPipelineSync(new RenderPipelineDescriptor
        {
            Label = "PBR_DeferredLightingPipeline",
            Layout = deferredPipelineLayout,
            Vertex = new VertexState
            {
                Module = deferredModule,
                EntryPoint = deferredShader.VertexEntryPoint,
            },
            Primitive = new PrimitiveState
            {
                Topology = PrimitiveTopology.TriangleList,
                FrontFace = FrontFace.CCW,
                CullMode = CullMode.None // No culling for fullscreen pass
            },
            Fragment = new FragmentState
            {
                Module = deferredModule,
                EntryPoint = deferredShader.FragmentEntryPoint,
                Targets =
                [
                    new ColorTargetState
                    {
                        Format = gBuffer.EmissiveFormat,
                        Blend = new BlendState
                        {
                            Color = new BlendComponent
                            {
                                Operation = BlendOperation.Add, SrcFactor = BlendFactor.One,
                                DstFactor = BlendFactor.One
                            },
                            Alpha = new BlendComponent
                            {
                                Operation = BlendOperation.Add, SrcFactor = BlendFactor.One,
                                DstFactor = BlendFactor.Zero
                            },
                        },
                        WriteMask = ColorWriteMask.All
                    }
                ],
            }
        });

        return new PbrPipeline(loader, gBuffer, gBufferShader, deferredShader, gBufferPipeline,
            gBufferDoubleSidedPipeline, deferredLightingPipeline, gBufferSceneLayout, gBufferMaterialLayout, gBufferTextureLayout,
            deferredSceneLayout, deferredTextureLayout, materialSampler, gBufferSceneUniformBuffer,
            deferredSceneUniformBuffer, gBufferSceneBindGroup);

        static ColorTargetState Opaque(TextureFormat format) =>
            new() { Format = format, WriteMask = ColorWriteMask.All };
    }

    /// <summary>The scene buffers' layout (group 1), shared with every pipeline that draws opaque meshes.</summary>
    internal BindGroupLayout SceneDataLayout => _gBufferMaterialLayout;

    /// <summary>The material texture layout (group 2), shared with <see cref="ForwardPlusPipeline"/>.</summary>
    internal BindGroupLayout TextureLayout => _gBufferTextureLayout;

    public void WriteGBufferSceneUniforms(Queue queue, PbrGBufferShader.SceneUniform sceneUniform)
    {
        queue.WriteBuffer(_gBufferSceneUniformBuffer.Buffer, _gBufferSceneUniformBuffer.OffsetBytes,
            new ReadOnlySpan<PbrGBufferShader.SceneUniform>(ref sceneUniform));
    }

    public void WriteDeferredSceneUniforms(Queue queue, PbrDeferredLightingShader.SceneUniforms sceneUniform)
    {
        queue.WriteBuffer(_deferredSceneUniformBuffer.Buffer, _deferredSceneUniformBuffer.OffsetBytes,
            new ReadOnlySpan<PbrDeferredLightingShader.SceneUniforms>(ref sceneUniform));
    }

    /// <summary>
    /// Makes <paramref name="draw"/>'s <see cref="PbrInstancedMeshBuffer.Textures"/> match the textures assigned to it.
    /// Call before drawing it with any pipeline that uses these layouts.
    /// </summary>
    public void UpdateTextures(PbrInstancedMeshBuffer draw)
    {
        var views = new MaterialTextureViews(draw.BaseColorTexture?.View ?? _loader.DefaultTexture.View,
            draw.NormalTexture?.View ?? _loader.DefaultNormal.View,
            draw.MetallicRoughnessTexture?.View ?? _loader.DefaultMetallicRoughnessAo.View,
            draw.EmissiveTexture?.View ?? _loader.DefaultEmissive.View,
            draw.OcclusionTexture?.View ?? _loader.DefaultMetallicRoughnessAo.View);
        if (draw.Textures is { } current && current.Owner == _textureSets && current.Views == views) return;
        draw.Textures?.Release();
        draw.Textures = _textureSets.Acquire(views);
    }

    /// <summary>
    /// Binds what every opaque draw shares: the scene buffers with the meshlets <paramref name="view"/> sees (group 1)
    /// and their indices. The view must have been culled, and nothing culled since.
    /// </summary>
    internal void BindScene(RenderPassEncoder pass, MeshletView view)
    {
        var scene = _loader.SceneBuffers;
        var buffers = new SceneDataBuffers(scene.Materials.Buffer, scene.Instances.Buffer, view.Visible,
            scene.MeshletData.Buffer, scene.Vertices.Buffer);
        if (_sceneData is not { } data || data.Buffers != buffers)
        {
            if (_sceneData is { } stale) _loader.Retire(stale.BindGroup);
            _sceneData = data = (buffers, _gBufferShader.CreateBindGroup1(_loader.Gpu.Device, _gBufferMaterialLayout,
                buffers.Materials, buffers.Instances, buffers.VisibleMeshlets, buffers.MeshletData, buffers.Vertices));
        }

        pass.SetBindGroup(1, data.BindGroup);
        pass.SetIndexBuffer(view.Indices, IndexFormat.Uint32);
    }

    /// <summary>
    /// Draws what <paramref name="view"/> sees, a draw per bucket. Group 0 must be bound; this binds the others.
    /// </summary>
    /// <param name="pipelineFor">The pipeline for a bucket; all of them share group 0 and the scene's layouts.</param>
    internal void DrawView(RenderPassEncoder pass, MeshletView view, MeshletPhases phases,
        Func<MeshletBucket, RenderPipeline> pipelineFor)
    {
        if (!view.Drawable) return;
        BindScene(pass, view);
        RenderPipeline? boundPipeline = null;
        MaterialTextureSet? boundTextures = null;
        var buckets = view.Draws.Buckets;
        for (var i = 0; i < buckets.Length; i++)
        {
            var pipeline = pipelineFor(buckets[i]);
            if (!ReferenceEquals(pipeline, boundPipeline)) pass.SetPipeline(boundPipeline = pipeline);
            if (buckets[i].Textures is { } textures && !ReferenceEquals(textures, boundTextures))
            {
                pass.SetBindGroup(2, textures.BindGroup);
                boundTextures = textures;
            }

            view.Draw(pass, i, phases);
        }
    }

    /// <summary>Begins a G-buffer pass, or returns false while the G-buffer has no size.</summary>
    /// <param name="load">Whether to draw over what is there instead of clearing.</param>
    internal bool TryBeginGBufferPass(CommandEncoder commands, bool load, PassTimestampWrites? timestamps,
        out RenderPassEncoder pass)
    {
        if (!_gBuffer.TryGetPbrGBufferPassViews(out var baseColor, out var normal, out var mrao,
                out var emissive, out var objectId, out var depthStencil))
        {
            pass = default;
            return false;
        }

        pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "PBR_GBuffer_Pass",
            TimestampWrites = timestamps,
            ColorAttachments =
            [
                Clear(baseColor.View, new Color(0, 0, 0, 0)),
                Clear(normal.View, new Color(0.5, 0.5, 0.5, 0)),
                Clear(mrao.View, new Color(0, 0.5, 1, 0)), // Clear M=0, R=0.5, AO=1
                Clear(emissive.View, new Color(0, 0, 0, 0)),
                Clear(objectId.View, new Color(0, 0, 0, 0))
            ],
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = depthStencil.View,
                DepthLoadOp = load ? LoadOp.Load : LoadOp.Clear,
                DepthStoreOp = StoreOp.Store,
                DepthClearValue = 0.0f,
                DepthReadOnly = false,
                // The depth format has no stencil aspect, so the stencil load and store ops stay undefined.
                StencilReadOnly = true,
            },
        });
        return true;

        RenderPassColorAttachment Clear(TextureView view, Color clearValue) => new()
        {
            View = view, LoadOp = load ? LoadOp.Load : LoadOp.Clear, StoreOp = StoreOp.Store, ClearValue = clearValue
        };
    }

    /// <summary>Draws what <paramref name="view"/> sees into the G-buffer pass.</summary>
    internal void DrawGBuffer(RenderPassEncoder pass, MeshletView view, MeshletPhases phases)
    {
        pass.SetBindGroup(0, _gBufferSceneBindGroup);
        DrawView(pass, view, phases, _gBufferPipelineFor);
    }

    internal void ApplyDeferredLighting(Queue queue, Buffer lightsBuffer, u32 lightCount, SkyPipeline sky,
        ProbePipeline probes, PassTimestampWrites? timestamps)
    {
        // Get G-Buffer views needed as input for the lighting pass
        if (!_gBuffer.TryGetPbrDeferredInputViews(out var baseColor, out var normal, out var mrao,
                out var emissive, out var depth))
        {
            _loader.Logger.LogInformation("Warning: GBuffer views not available for deferred lighting pass.");
            return;
        }

        if (_deferredSceneBindGroup is not null) _loader.Retire(_deferredSceneBindGroup);
        if (_deferredTextureBindGroup is not null) _loader.Retire(_deferredTextureBindGroup);

        // Create BindGroup 0 (Scene Uniforms, Lights, Sky, Probes)
        _deferredSceneBindGroup = _deferredShader.CreateBindGroup0(_loader.Gpu.Device, _deferredSceneLayout,
            _deferredSceneUniformBuffer.Buffer, lightsBuffer, sky.Diffuse, sky.ReflectionView, sky.Sampler,
            probes.ProbesBuffer, probes.ReflectionArrayView,
            ubSceneOffset: _deferredSceneUniformBuffer.OffsetBytes, ubSceneSize: _deferredSceneUniformBuffer.Size,
            lightsBufferSize: (u64)Marshal.SizeOf<LightData>() * lightCount,
            probesBufferSize: probes.ProbesBufferSize);

        // Create BindGroup 1 (G-Buffer Textures + Sampler)
        _deferredTextureBindGroup = _deferredShader.CreateBindGroup1(_loader.Gpu.Device, _deferredTextureLayout,
            baseColor.View, normal.View, mrao.View, depth.View
        );

        using var commands = _loader.Gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor
        {
            Label = "PBR_Deferred_Encoder"
        });
        using (var pass = commands.BeginRenderPass(new RenderPassDescriptor
               {
                   Label = "PBR_Deferred_Pass",
                   TimestampWrites = timestamps,
                   ColorAttachments =
                   [
                       new RenderPassColorAttachment { View = emissive.View, LoadOp = LoadOp.Load, StoreOp = StoreOp.Store }
                   ],
               }))
        {
            pass.SetPipeline(_deferredLightingPipeline);
            pass.SetBindGroup(0, _deferredSceneBindGroup);
            pass.SetBindGroup(1, _deferredTextureBindGroup);
            pass.Draw(3, 1, 0, 0); // Draw fullscreen triangle
        }

        commands.FinishAndSubmit(queue);
    }

    public void Dispose()
    {
        if (_deferredSceneBindGroup is not null) _loader.Retire(_deferredSceneBindGroup);
        if (_deferredTextureBindGroup is not null) _loader.Retire(_deferredTextureBindGroup);
        _loader.Retire(_gBufferSceneBindGroup);
        _loader.Retire(_gBufferPipeline);
        _loader.Retire(_gBufferDoubleSidedPipeline);
        _loader.Retire(_deferredLightingPipeline);
        _loader.Retire(_gBufferSceneLayout);
        _loader.Retire(_gBufferMaterialLayout);
        _loader.Retire(_gBufferTextureLayout);
        _loader.Retire(_deferredSceneLayout);
        _loader.Retire(_deferredTextureLayout);
        _loader.Retire(_materialSampler);
        if (_sceneData is { } sceneData) _loader.Retire(sceneData.BindGroup);
        _textureSets.Dispose();
        _gBufferSceneUniformBuffer.Dispose();
        _deferredSceneUniformBuffer.Dispose();
    }

    public bool IsUpToDate(IPbrGBufferShader gBufferShader, IPbrDeferredLightingShader deferredShader)
    {
        return _gBufferShader == gBufferShader && _deferredShader == deferredShader;
    }
}