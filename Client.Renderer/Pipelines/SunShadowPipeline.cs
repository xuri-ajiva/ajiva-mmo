using System.Numerics;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Resources;
using Client.Renderer.Shadows;
using Client.WebGpu;
using Client.Wgsl;
using GlmSharp;
using WebGpuSharp;

namespace Client.Renderer.Pipelines;

/// <summary>
/// Renders the sun's shadow cascades (<see cref="ShadowCascades"/>, <see cref="ShadowDepthShader"/>) into one depth
/// texture array, a layer per cascade, and holds what the Forward+ lit pass needs to sample them: the receiver
/// uniforms, the array view and a comparison sampler.
/// </summary>
/// <remarks>
/// The map keeps its size and the uniforms stay bound while shadows are off; the lit pass then reads
/// <c>enabled = 0</c> and never samples it.
/// </remarks>
public sealed class SunShadowPipeline : IDisposable
{
    public const TextureFormat DepthFormat = TextureFormat.Depth32Float;

    private readonly ResourceManager _loader;
    private readonly IShadowDepthShader _shader;

    // Opaque materials need no fragment shader, which keeps early depth testing; masked ones run the alpha test.
    private readonly RenderPipeline _opaquePipeline;
    private readonly RenderPipeline _opaqueDoubleSidedPipeline; // Same, without back-face culling
    private readonly RenderPipeline _maskedPipeline;
    private readonly RenderPipeline _maskedDoubleSidedPipeline;
    private RenderPipeline? _boundPipeline;
    private readonly BindGroupLayout _casterLayout;
    private readonly AjivaBuffer<ShadowDepthShader.CasterUniforms>[] _casterUniforms;
    private readonly BindGroup[] _casterBindGroups;
    private readonly AjivaBuffer<PbrForwardShader.ShadowUniforms> _receiverUniforms;
    private readonly ShadowCascade[] _cascades = new ShadowCascade[ShadowCascades.MaxCount];

    private Texture? _map;
    private TextureView? _mapView;
    private readonly TextureView?[] _layerViews = new TextureView?[ShadowCascades.MaxCount];
    private u32 _mapSize;

    /// <param name="materials">Supplies the material and texture group layouts (groups 1 and 2).</param>
    /// <param name="vertexLayout">The vertex and instance buffer layout of the meshes, as the lit pass uses it.</param>
    public SunShadowPipeline(ResourceManager loader, IShadowDepthShader shader, PbrPipeline materials,
        VertexBufferLayout[] vertexLayout)
    {
        _loader = loader;
        _shader = shader;
        var device = loader.Gpu.Device;

        _casterLayout = shader.CreateBindGroupLayout0(device);
        using var layout =
            shader.CreatePipelineLayout(device, _casterLayout, materials.MaterialLayout, materials.TextureLayout);
        using var module = shader.CreateShaderModule(device);
        _opaquePipeline = CreatePipeline("SunShadow", CullMode.Back, alphaTest: false);
        _opaqueDoubleSidedPipeline = CreatePipeline("SunShadow_DoubleSided", CullMode.None, alphaTest: false);
        _maskedPipeline = CreatePipeline("SunShadow_Masked", CullMode.Back, alphaTest: true);
        _maskedDoubleSidedPipeline = CreatePipeline("SunShadow_Masked_DoubleSided", CullMode.None, alphaTest: true);

        _casterUniforms = new AjivaBuffer<ShadowDepthShader.CasterUniforms>[ShadowCascades.MaxCount];
        _casterBindGroups = new BindGroup[ShadowCascades.MaxCount];
        for (var i = 0; i < ShadowCascades.MaxCount; i++)
        {
            _casterUniforms[i] = loader.CreateBuffer<ShadowDepthShader.CasterUniforms>(
                BufferUsage.Uniform | BufferUsage.CopyDst, 1, $"Sun Shadow Caster Uniforms {i}");
            _casterBindGroups[i] = shader.CreateBindGroup0(device, _casterLayout, _casterUniforms[i].Buffer,
                ubCasterOffset: _casterUniforms[i].OffsetBytes, ubCasterSize: _casterUniforms[i].Size);
        }

        _receiverUniforms = loader.CreateBuffer<PbrForwardShader.ShadowUniforms>(
            BufferUsage.Uniform | BufferUsage.CopyDst, 1, "Sun Shadow Receiver Uniforms");
        ShadowSampler = device.CreateSampler(new SamplerDescriptor
        {
            Label = "Sun Shadow Sampler",
            AddressModeU = AddressMode.ClampToEdge,
            AddressModeV = AddressMode.ClampToEdge,
            AddressModeW = AddressMode.ClampToEdge,
            // Linear with a comparison filters the four nearest results: one tap is already 2x2 PCF.
            MagFilter = FilterMode.Linear,
            MinFilter = FilterMode.Linear,
            MipmapFilter = MipmapFilterMode.Nearest,
            LodMinClamp = 0,
            LodMaxClamp = 1,
            Compare = CompareFunction.LessEqual,
        }) ?? throw new InvalidOperationException("Dawn could not create the shadow sampler.");
        EnsureMap(new SunShadows().MapSize);

        RenderPipeline CreatePipeline(string label, CullMode cullMode, bool alphaTest) =>
            device.CreateRenderPipelineSync(new RenderPipelineDescriptor
            {
                Label = label,
                Layout = layout,
                Vertex = new VertexState { Module = module, EntryPoint = shader.VertexEntryPoint, Buffers = vertexLayout },
                Primitive = new PrimitiveState
                {
                    Topology = PrimitiveTopology.TriangleList,
                    FrontFace = FrontFace.CCW,
                    CullMode = cullMode,
                },
                DepthStencil = new DepthStencilState
                {
                    Format = DepthFormat,
                    DepthCompare = CompareFunction.LessEqual,
                    DepthWriteEnabled = OptionalBool.True,
                    StencilFront = new StencilFaceState { Compare = CompareFunction.Always },
                    StencilBack = new StencilFaceState { Compare = CompareFunction.Always },
                },
                Multisample = new MultisampleState { Count = 1, Mask = u32.MaxValue },
                Fragment = alphaTest
                    ? new FragmentState { Module = module, EntryPoint = shader.FragmentEntryPoint, Targets = [] }
                    : null,
            });
    }

    /// <summary>Cascades to render this frame; 0 while shadows are off.</summary>
    public i32 CascadeCount { get; private set; }

    /// <summary>The receiver uniforms the lit pass binds as <c>ubShadow</c>.</summary>
    public AjivaBuffer<PbrForwardShader.ShadowUniforms> ReceiverUniforms => _receiverUniforms;

    /// <summary>All cascades as one array view, for the lit pass.</summary>
    public TextureView MapView => _mapView!;

    public Sampler ShadowSampler { get; }

    /// <summary>
    /// Fits the cascades to the camera and writes the caster and receiver uniforms. With shadows off, or without a
    /// light to follow, only the receiver uniforms are written, saying so.
    /// </summary>
    /// <param name="light">The directional light the shadows follow: its index in the lights buffer and the direction
    /// its light travels; none to turn shadows off.</param>
    public void Prepare(Queue queue, SunShadows settings, Matrix4x4 view, Matrix4x4 projection,
        (u32 Index, Vector3 Direction)? light)
    {
        EnsureMap(Math.Clamp(settings.MapSize, 256u, 8192u));
        CascadeCount = settings.Enabled && light is not null
            ? ShadowCascades.Compute(view, projection, light.Value.Direction, settings, _cascades)
            : 0;

        for (var i = 0; i < CascadeCount; i++)
        {
            var caster = new ShadowDepthShader.CasterUniforms { LightViewProjectionRef = _cascades[i].ViewProjection };
            queue.WriteBuffer(_casterUniforms[i].Buffer, _casterUniforms[i].OffsetBytes,
                new ReadOnlySpan<ShadowDepthShader.CasterUniforms>(ref caster));
        }

        var last = _cascades[Math.Max(CascadeCount - 1, 0)];
        var receiver = new PbrForwardShader.ShadowUniforms
        {
            Enabled = CascadeCount > 0 ? 1u : 0u,
            LightIndex = light?.Index ?? u32.MaxValue,
            CascadeCount = (u32)CascadeCount,
            FilterRadius = Math.Min(settings.FilterRadius, 4u),
            DepthBias = settings.DepthBias,
            NormalOffset = settings.NormalOffset,
            BlendFraction = Math.Clamp(settings.BlendFraction, 0f, 1f),
            InverseMapSize = 1f / _mapSize,
            // Unused cascades repeat the last one, so no lookup ever reads garbage.
            Cascade0Ref = Cascade(0).ViewProjection,
            Cascade1Ref = Cascade(1).ViewProjection,
            Cascade2Ref = Cascade(2).ViewProjection,
            Cascade3Ref = Cascade(3).ViewProjection,
            SplitFar = new vec4(Cascade(0).SplitFar, Cascade(1).SplitFar, Cascade(2).SplitFar, Cascade(3).SplitFar),
            TexelWorldSize = new vec4(Cascade(0).TexelWorldSize, Cascade(1).TexelWorldSize,
                Cascade(2).TexelWorldSize, Cascade(3).TexelWorldSize),
        };
        queue.WriteBuffer(_receiverUniforms.Buffer, _receiverUniforms.OffsetBytes,
            new ReadOnlySpan<PbrForwardShader.ShadowUniforms>(ref receiver));

        ShadowCascade Cascade(i32 i) => i < CascadeCount ? _cascades[i] : last;
    }

    /// <summary>Begins the depth pass of one cascade; draw the casters with <see cref="DrawMesh"/>.</summary>
    internal RenderPassEncoder BeginCascadePass(CommandEncoder commands, i32 cascade)
    {
        var pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = $"SunShadow_Cascade{cascade}",
            ColorAttachments = [],
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = _layerViews[cascade]!,
                DepthLoadOp = LoadOp.Clear,
                DepthStoreOp = StoreOp.Store,
                DepthClearValue = 1.0f,
                // The depth format has no stencil aspect, so the stencil load and store ops stay undefined.
                StencilReadOnly = true,
            },
        });
        pass.SetPipeline(_opaquePipeline);
        _boundPipeline = _opaquePipeline;
        pass.SetBindGroup(0, _casterBindGroups[cascade]);
        return pass;
    }

    /// <summary>Draws one mesh's instances into the current cascade; its material bind groups must be current.</summary>
    public void DrawMesh(RenderPassEncoder pass, PbrInstancedMeshBuffer instance)
    {
        if (instance.InstanceInfos.Length == 0) return;

        var (vertexBuffer, indexBuffer, instanceBuffer, textureBindGroup, materialBindGroup, instances) = instance;
        if (textureBindGroup is null || materialBindGroup is null || instanceBuffer is null) return;

        var pipeline = (instance.MaterialUniform.AlphaMode == 1u /* Mask */, instance.DoubleSided) switch
        {
            (false, false) => _opaquePipeline,
            (false, true) => _opaqueDoubleSidedPipeline,
            (true, false) => _maskedPipeline,
            (true, true) => _maskedDoubleSidedPipeline,
        };
        if (!ReferenceEquals(pipeline, _boundPipeline))
        {
            pass.SetPipeline(pipeline);
            _boundPipeline = pipeline;
        }

        pass.SetBindGroup(1, materialBindGroup);
        pass.SetBindGroup(2, textureBindGroup);
        pass.SetVertexBuffer(0, vertexBuffer.Buffer, vertexBuffer.OffsetBytes, vertexBuffer.Size);
        pass.SetVertexBuffer(1, instanceBuffer.Buffer, instanceBuffer.OffsetBytes, instanceBuffer.Size);
        indexBuffer.Bind(pass);
        pass.DrawIndexed(indexBuffer.Count, (u32)instances.Count, 0, 0, 0);
    }

    private void EnsureMap(u32 size)
    {
        if (_map is not null && _mapSize == size) return;

        ReleaseMap();
        _map = _loader.Gpu.Device.CreateTexture(new TextureDescriptor
        {
            Label = "Sun Shadow Map",
            Usage = TextureUsage.RenderAttachment | TextureUsage.TextureBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(size, size, ShadowCascades.MaxCount),
            Format = DepthFormat,
            MipLevelCount = 1,
            SampleCount = 1,
        });
        _mapView = _map.CreateView(new TextureViewDescriptor
        {
            Label = "Sun Shadow Map - Cascades",
            Format = DepthFormat,
            Dimension = TextureViewDimension.D2Array,
            Aspect = TextureAspect.All,
            BaseMipLevel = 0,
            MipLevelCount = 1,
            BaseArrayLayer = 0,
            ArrayLayerCount = ShadowCascades.MaxCount,
        });
        for (var i = 0; i < ShadowCascades.MaxCount; i++)
        {
            _layerViews[i] = _map.CreateView(new TextureViewDescriptor
            {
                Label = $"Sun Shadow Map - Cascade {i}",
                Format = DepthFormat,
                Dimension = TextureViewDimension.D2,
                Aspect = TextureAspect.All,
                BaseMipLevel = 0,
                MipLevelCount = 1,
                BaseArrayLayer = (u32)i,
                ArrayLayerCount = 1,
            });
        }

        _mapSize = size;
    }

    private void ReleaseMap()
    {
        foreach (var view in _layerViews)
            if (view is not null) _loader.Retire(view);
        Array.Clear(_layerViews);
        if (_mapView is not null) _loader.Retire(_mapView);
        if (_map is not null) _loader.Retire(_map);
        (_map, _mapView) = (null, null);
    }

    public bool IsUpToDate(IShadowDepthShader shader) => _shader == shader;

    public void Dispose()
    {
        ReleaseMap();
        foreach (var bindGroup in _casterBindGroups) _loader.Retire(bindGroup);
        foreach (var buffer in _casterUniforms) buffer.Dispose();
        _receiverUniforms.Dispose();
        _loader.Retire(ShadowSampler);
        _loader.Retire(_opaquePipeline);
        _loader.Retire(_opaqueDoubleSidedPipeline);
        _loader.Retire(_maskedPipeline);
        _loader.Retire(_maskedDoubleSidedPipeline);
        _loader.Retire(_casterLayout);
    }
}
