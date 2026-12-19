using System.Numerics;
using Client.Renderer.Culling;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Profiling;
using Client.Renderer.Resources;
using Client.Renderer.Shadows;
using Client.WebGpu;
using Client.Wgsl;
using GlmSharp;
using Interception;
using WebGpuSharp;

namespace Client.Renderer.Pipelines;

/// <summary>What one shadow cascade did in the last frame.</summary>
/// <param name="Rendered">Whether its static casters were drawn again; false while its cached map still held.</param>
/// <param name="Draws">Draws made into it, static and dynamic.</param>
/// <param name="Culled">Draws skipped because their world box missed it.</param>
public readonly record struct ShadowCascadeStats(bool Rendered, i32 Draws, i32 Culled);

/// <summary>
/// Renders the sun's shadow cascades (<see cref="ShadowCascades"/>, <see cref="ShadowDepthShader"/>), a layer per
/// cascade, and holds what the Forward+ lit pass needs to sample them: the receiver uniforms, the array view and a
/// comparison sampler.
/// </summary>
/// <remarks>
/// Static casters are cached: a cascade's static map is drawn again only when the cascade moved (it stays put while
/// its slice fits its padded box, see <see cref="ShadowCascades.Update"/>), the map was resized, or the static scene
/// changed (<see cref="StaticSignature"/>). Dynamic casters, when a frame has any, go on a live copy of the static maps,
/// which the lit pass then samples. While shadows are off the uniforms stay bound and say so, and the lit pass never
/// samples the maps.
/// <para>
/// Glass goes into color maps of half the size, holding what it lets through. They need no depth test: where an opaque
/// caster is in the way there is no light to tint. A single height per texel means that something between two panes is
/// tinted by both.
/// </para>
/// </remarks>
[ExcludeFromInterception] // The draw loop is hot: no per-call instrumentation.
public sealed class SunShadowPipeline : IDisposable
{
    public const TextureFormat DepthFormat = TextureFormat.Depth32Float;

    /// <summary>Light let through, multiplied up, and the height of the highest glass.</summary>
    private const TextureFormat GlassFormat = TextureFormat.RGBA16Float;

    private readonly ResourceManager _loader;
    private readonly IShadowDepthShader _shader;
    private readonly PbrPipeline _materials;
    private readonly MeshletPipeline _meshlets;

    // Opaque materials need neither a fragment shader (which keeps early depth testing) nor textures; masked ones run
    // the alpha test.
    private readonly RenderPipeline _opaquePipeline;
    private readonly RenderPipeline _opaqueDoubleSidedPipeline; // Same, without back-face culling
    private readonly RenderPipeline _maskedPipeline;
    private readonly RenderPipeline _maskedDoubleSidedPipeline;
    private readonly RenderPipeline _glassPipeline;
    private readonly RenderPipeline _glassDoubleSidedPipeline;
    private readonly Func<MeshletBucket, RenderPipeline> _pipelineFor, _glassPipelineFor;
    private readonly MeshletView[] _staticViews = new MeshletView[ShadowCascades.MaxCount];
    private readonly MeshletView[] _dynamicViews = new MeshletView[ShadowCascades.MaxCount];
    private readonly MeshletView[] _glassViews = new MeshletView[ShadowCascades.MaxCount];
    private readonly BindGroupLayout _casterLayout;
    private readonly AjivaBuffer<ShadowDepthShader.CasterUniforms>[] _casterUniforms;
    private readonly BindGroup[] _casterBindGroups;
    private readonly AjivaBuffer<PbrForwardShader.ShadowUniforms> _receiverUniforms;

    private readonly ShadowCascade[] _cascades = new ShadowCascade[ShadowCascades.MaxCount];
    private readonly ShadowCascadeStats[] _stats = new ShadowCascadeStats[ShadowCascades.MaxCount];
    private readonly bool[] _placed = new bool[ShadowCascades.MaxCount];
    // Whether each static layer holds the static casters for its cascade's current placement.
    private readonly bool[] _staticValid = new bool[ShadowCascades.MaxCount];
    private i32 _staticSignature;
    // The same for the glass layers, which hold static and dynamic glass alike.
    private readonly bool[] _glassValid = new bool[ShadowCascades.MaxCount];
    private i32 _glassSignature;
    private readonly bool[] _hadDynamicGlass = new bool[ShadowCascades.MaxCount];
    private u32 _glassCascades; // Bit n: cascade n has glass this frame.

    private CascadeMaps? _static;
    private CascadeMaps? _live;
    private CascadeMaps? _glass;
    private readonly CascadeMaps _noGlass;
    private bool _sampleLive;
    private u32 _mapSize;

    /// <param name="materials">Supplies the scene buffers and material textures (groups 1 and 2).</param>
    /// <param name="meshlets">Culls the casters of each cascade.</param>
    internal SunShadowPipeline(ResourceManager loader, IShadowDepthShader shader, PbrPipeline materials,
        MeshletPipeline meshlets)
    {
        _loader = loader;
        _shader = shader;
        _materials = materials;
        _meshlets = meshlets;
        var device = loader.Gpu.Device;

        _casterLayout = shader.CreateBindGroupLayout0(device);
        using var maskedLayout =
            shader.CreatePipelineLayout(device, _casterLayout, materials.SceneDataLayout, materials.TextureLayout);
        using var opaqueLayout = device.CreatePipelineLayout(new PipelineLayoutDescriptor
        {
            Label = "SunShadow_Opaque_Layout",
            BindGroupLayouts = [_casterLayout, materials.SceneDataLayout],
        });
        using var module = shader.CreateShaderModule(device);
        _opaquePipeline = CreatePipeline("SunShadow", opaqueLayout, CullMode.Back, alphaTest: false);
        _opaqueDoubleSidedPipeline =
            CreatePipeline("SunShadow_DoubleSided", opaqueLayout, CullMode.None, alphaTest: false);
        _maskedPipeline = CreatePipeline("SunShadow_Masked", maskedLayout, CullMode.Back, alphaTest: true);
        _maskedDoubleSidedPipeline =
            CreatePipeline("SunShadow_Masked_DoubleSided", maskedLayout, CullMode.None, alphaTest: true);
        _glassPipeline = CreateGlassPipeline("SunShadow_Glass", CullMode.Back);
        _glassDoubleSidedPipeline = CreateGlassPipeline("SunShadow_Glass_DoubleSided", CullMode.None);
        _glassPipelineFor = bucket => bucket.DoubleSided ? _glassDoubleSidedPipeline : _glassPipeline;
        _pipelineFor = bucket => (bucket.Masked, bucket.DoubleSided) switch
        {
            (false, false) => _opaquePipeline,
            (false, true) => _opaqueDoubleSidedPipeline,
            (true, false) => _maskedPipeline,
            (true, true) => _maskedDoubleSidedPipeline,
        };

        _casterUniforms = new AjivaBuffer<ShadowDepthShader.CasterUniforms>[ShadowCascades.MaxCount];
        _casterBindGroups = new BindGroup[ShadowCascades.MaxCount];
        for (var i = 0; i < ShadowCascades.MaxCount; i++)
        {
            _staticViews[i] = new MeshletView(loader, $"Sun Shadow Static {i}");
            _dynamicViews[i] = new MeshletView(loader, $"Sun Shadow Dynamic {i}");
            _glassViews[i] = new MeshletView(loader, $"Sun Shadow Glass {i}");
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
        GlassSampler = device.CreateSampler(new SamplerDescriptor
        {
            Label = "Sun Shadow Glass Sampler",
            AddressModeU = AddressMode.ClampToEdge,
            AddressModeV = AddressMode.ClampToEdge,
            AddressModeW = AddressMode.ClampToEdge,
            MagFilter = FilterMode.Linear,
            MinFilter = FilterMode.Linear,
            MipmapFilter = MipmapFilterMode.Nearest,
            LodMinClamp = 0,
            LodMaxClamp = 1,
            MaxAnisotropy = 1,
        }) ?? throw new InvalidOperationException("Dawn could not create the glass sampler.");
        _noGlass = new CascadeMaps(loader, 1, "Sun Shadow No Glass", GlassFormat, TextureUsage.None);
        EnsureMaps(new SunShadows().MapSize);

        RenderPipeline CreateGlassPipeline(string label, CullMode cullMode) =>
            device.CreateRenderPipelineSync(new RenderPipelineDescriptor
            {
                Label = label,
                Layout = maskedLayout,
                Vertex = new VertexState { Module = module, EntryPoint = shader.VertexEntryPoint },
                Primitive = new PrimitiveState
                {
                    Topology = PrimitiveTopology.TriangleList,
                    FrontFace = FrontFace.CCW,
                    CullMode = cullMode,
                },
                Multisample = new MultisampleState { Count = 1, Mask = u32.MaxValue },
                Fragment = new FragmentState
                {
                    Module = module,
                    EntryPoint = shader.FragmentEntryPoint,
                    Targets =
                    [
                        new ColorTargetState
                        {
                            Format = GlassFormat,
                            WriteMask = ColorWriteMask.All,
                            Blend = new BlendState
                            {
                                Color = new BlendComponent
                                {
                                    Operation = BlendOperation.Add, SrcFactor = BlendFactor.Dst, DstFactor = BlendFactor.Zero,
                                },
                                Alpha = new BlendComponent
                                {
                                    Operation = BlendOperation.Max, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.One,
                                },
                            },
                        },
                    ],
                },
            });

        RenderPipeline CreatePipeline(string label, PipelineLayout layout, CullMode cullMode, bool alphaTest) =>
            device.CreateRenderPipelineSync(new RenderPipelineDescriptor
            {
                Label = label,
                Layout = layout,
                Vertex = new VertexState { Module = module, EntryPoint = shader.VertexEntryPoint },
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

    /// <summary>Cascades in use this frame; 0 while shadows are off.</summary>
    public i32 CascadeCount { get; private set; }

    public ReadOnlySpan<ShadowCascadeStats> Stats => _stats.AsSpan(0, CascadeCount);

    /// <summary>The receiver uniforms the lit pass binds as <c>ubShadow</c>.</summary>
    public AjivaBuffer<PbrForwardShader.ShadowUniforms> ReceiverUniforms => _receiverUniforms;

    /// <summary>All cascades as one array view, for the lit pass: the live maps when this frame had dynamic casters.</summary>
    public TextureView MapView => (_sampleLive ? _live! : _static!).ArrayView;

    public Sampler ShadowSampler { get; }

    /// <summary>All cascades' glass as one array view; a single empty texel each while no cascade has any.</summary>
    public TextureView GlassMapView => (_glassCascades != 0 ? _glass! : _noGlass).ArrayView;

    public Sampler GlassSampler { get; }

    /// <summary>
    /// A cheap fingerprint of the static casters: which draws there are and anything that changes what they cast
    /// (their mesh, textures, instances). A different value redraws every cached cascade.
    /// </summary>
    public static i32 StaticSignature(IReadOnlyList<PbrInstancedMeshBuffer> meshes, bool drawPending)
    {
        var hash = new HashCode();
        hash.Add(meshes);
        hash.Add(drawPending);
        foreach (var mesh in meshes)
        {
            hash.Add(mesh.Mesh.Data);
            hash.Add(mesh.MeshPending);
            hash.Add(mesh.DoubleSided);
            hash.Add(mesh.Textures);
            hash.Add(mesh.MaterialIndex);
            hash.Add(mesh.InstanceInfos.Length);
            hash.Add(mesh.FirstInstance);
        }

        return hash.ToHashCode();
    }

    /// <summary>
    /// Fits the cascades to the camera, writes the uniforms and decides which cached cascades must be drawn again.
    /// With shadows off, or without a light to follow, only the receiver uniforms are written, saying so.
    /// </summary>
    /// <param name="light">The directional light the shadows follow: its index in the lights buffer and the direction
    /// its light travels; none to turn shadows off.</param>
    /// <param name="drawPending">Whether static casters whose mesh is still a placeholder cast too.</param>
    public void Prepare(Queue queue, SunShadows settings, Matrix4x4 view, Matrix4x4 projection,
        (u32 Index, Vector3 Direction)? light, IReadOnlyList<PbrInstancedMeshBuffer> staticCasters, bool drawPending,
        IReadOnlyList<PbrInstancedMeshBuffer> dynamicCasters)
    {
        var staticSignature = StaticSignature(staticCasters, drawPending);
        EnsureMaps(Math.Clamp(settings.MapSize, 256u, 8192u));
        CascadeCount = settings.Enabled && light is not null
            ? ShadowCascades.Update(view, projection, light.Value.Direction, settings, _cascades, _placed)
            : 0;
        if (staticSignature != _staticSignature)
        {
            Array.Clear(_staticValid);
            _staticSignature = staticSignature;
        }

        for (var i = 0; i < CascadeCount; i++)
        {
            _stats[i] = new ShadowCascadeStats(_placed[i] || !_staticValid[i], 0, 0);
            var caster = new ShadowDepthShader.CasterUniforms { LightViewProjectionRef = _cascades[i].ViewProjection };
            queue.WriteBuffer(_casterUniforms[i].Buffer, _casterUniforms[i].OffsetBytes,
                new ReadOnlySpan<ShadowDepthShader.CasterUniforms>(ref caster));
        }

        ListGlass(settings, staticCasters, drawPending, dynamicCasters);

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
            DepthRange = new vec4(Cascade(0).DepthRange, Cascade(1).DepthRange, Cascade(2).DepthRange,
                Cascade(3).DepthRange),
            SunTangent = MathF.Tan(f32.DegreesToRadians(Math.Clamp(settings.SunAngle, 0f, 20f)) * 0.5f),
            GlassCascades = _glassCascades,
        };
        queue.WriteBuffer(_receiverUniforms.Buffer, _receiverUniforms.OffsetBytes,
            new ReadOnlySpan<PbrForwardShader.ShadowUniforms>(ref receiver));

        ShadowCascade Cascade(i32 i) => i < CascadeCount ? _cascades[i] : last;
    }

    /// <summary>Lists the glass of each cascade and decides which glass layers must be drawn again.</summary>
    private void ListGlass(SunShadows settings, IReadOnlyList<PbrInstancedMeshBuffer> staticCasters, bool drawPending,
        IReadOnlyList<PbrInstancedMeshBuffer> dynamicCasters)
    {
        _glassCascades = 0;
        var signature = settings.ColoredGlass ? GlassSignature(staticCasters, drawPending) : 0;
        if (signature != _glassSignature)
        {
            Array.Clear(_glassValid);
            _glassSignature = signature;
        }

        for (var i = 0; i < CascadeCount; i++)
        {
            var draws = _glassViews[i].Draws;
            draws.Clear();
            if (_placed[i]) _glassValid[i] = false;
            if (!settings.ColoredGlass) continue;

            Add(staticCasters, drawPending);
            var dynamicFrom = draws.Batches.Length;
            Add(dynamicCasters, drawPending: true);
            if (draws.Batches.IsEmpty) continue;

            _glassCascades |= 1u << i;
            // Dynamic glass moves, and where it was last frame must be drawn over too.
            var hasDynamic = draws.Batches.Length > dynamicFrom;
            if (hasDynamic || _hadDynamicGlass[i]) _glassValid[i] = false;
            _hadDynamicGlass[i] = hasDynamic;

            void Add(IReadOnlyList<PbrInstancedMeshBuffer> casters, bool drawPending)
            {
                foreach (var caster in casters)
                {
                    if (!caster.Transparent || (caster.MeshPending && !drawPending)) continue;
                    if (caster.WorldBounds is var (min, max) && !ShadowCascades.Overlaps(_cascades[i], min, max)) continue;
                    draws.Add(caster, opaqueTextures: true);
                }
            }
        }

        if (_glassCascades != 0)
            _glass ??= new CascadeMaps(_loader, Math.Max(_mapSize / 2, 1), "Sun Shadow Glass", GlassFormat, TextureUsage.None);
    }

    /// <summary>Like <see cref="StaticSignature"/>, for the colors of glass.</summary>
    private static i32 GlassSignature(IReadOnlyList<PbrInstancedMeshBuffer> meshes, bool drawPending)
    {
        var hash = new HashCode();
        hash.Add(StaticSignature(meshes, drawPending));
        foreach (var mesh in meshes)
            if (mesh.Transparent) hash.Add(mesh.Material.BaseColorFactorRef);
        return hash.ToHashCode();
    }

    /// <summary>Draws the glass of <paramref name="cascade"/> into its layer, unless that still holds.</summary>
    internal void DrawGlass(CommandEncoder commands, Queue queue, i32 cascade, GpuTimer? timer)
    {
        if ((_glassCascades & (1u << cascade)) == 0 || _glassValid[cascade]) return;
        _glassValid[cascade] = true;
        var view = _glassViews[cascade];
        CullMeshlets(commands, queue, cascade, view, timer);
        using var pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = $"SunShadow_Glass{cascade}",
            TimestampWrites = timer?.Pass(RenderPassNames.SunShadows),
            ColorAttachments =
            [
                new RenderPassColorAttachment
                {
                    View = _glass!.Layers[cascade], LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store,
                    ClearValue = new Color(1, 1, 1, 0),
                },
            ],
        });
        pass.SetBindGroup(0, _casterBindGroups[cascade]);
        _materials.DrawView(pass, view, MeshletPhases.Early, _glassPipelineFor);
    }

    /// <summary>
    /// Draws the static casters of <paramref name="cascade"/> into its cached map, unless that map still holds.
    /// </summary>
    internal void DrawStatic(CommandEncoder commands, Queue queue, i32 cascade,
        IReadOnlyList<PbrInstancedMeshBuffer> casters, bool drawPending, GpuTimer? timer)
    {
        if (!_stats[cascade].Rendered) return;
        _staticValid[cascade] = true;
        Cull(commands, queue, cascade, _staticViews[cascade], casters, drawPending, timer);
        using var pass = BeginPass(commands, _static!.Layers[cascade], LoadOp.Clear, $"SunShadow_Static{cascade}",
            timer?.Pass(RenderPassNames.SunShadows));
        Draw(pass, cascade, _staticViews[cascade]);
    }

    /// <summary>
    /// Copies the static map of <paramref name="cascade"/> into the live one and draws dynamic casters over it; the lit
    /// pass then samples the live maps this frame. Call for every cascade or for none.
    /// </summary>
    internal void DrawDynamic(CommandEncoder commands, Queue queue, i32 cascade,
        IReadOnlyList<PbrInstancedMeshBuffer> casters, GpuTimer? timer)
    {
        _live ??= new CascadeMaps(_loader, _mapSize, "Sun Shadow Map (live)", DepthFormat, TextureUsage.CopyDst);
        _sampleLive = true;
        Cull(commands, queue, cascade, _dynamicViews[cascade], casters, drawPending: true, timer);
        commands.CopyTextureToTexture(new TexelCopyTextureInfo { Texture = _static!.Texture, Origin = new Origin3D(0, 0, (u32)cascade) },
            new TexelCopyTextureInfo { Texture = _live.Texture, Origin = new Origin3D(0, 0, (u32)cascade) },
            new Extent3D(_mapSize, _mapSize, 1));
        using var pass = BeginPass(commands, _live.Layers[cascade], LoadOp.Load, $"SunShadow_Dynamic{cascade}",
            timer?.Pass(RenderPassNames.SunShadows));
        Draw(pass, cascade, _dynamicViews[cascade]);
    }

    /// <summary>Marks that this frame has no dynamic casters, so the lit pass samples the static maps.</summary>
    internal void UseStaticMaps() => _sampleLive = false;

    private RenderPassEncoder BeginPass(CommandEncoder commands, TextureView layer, LoadOp load, string label,
        PassTimestampWrites? timestamps)
    {
        var pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = label,
            TimestampWrites = timestamps,
            ColorAttachments = [],
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = layer,
                DepthLoadOp = load,
                DepthStoreOp = StoreOp.Store,
                DepthClearValue = 1.0f,
                // The depth format has no stencil aspect, so the stencil load and store ops stay undefined.
                StencilReadOnly = true,
            },
        });
        return pass;
    }

    /// <summary>Lists the casters whose world box the cascade touches and records the culling of their meshlets.</summary>
    private void Cull(CommandEncoder commands, Queue queue, i32 cascade, MeshletView view,
        IReadOnlyList<PbrInstancedMeshBuffer> casters, bool drawPending, GpuTimer? timer)
    {
        view.Draws.Clear();
        var (draws, culled) = (0, 0);
        foreach (var caster in casters)
        {
            if (caster.Transparent || (caster.MeshPending && !drawPending)) continue;
            if (caster.WorldBounds is var (min, max) && !ShadowCascades.Overlaps(_cascades[cascade], min, max))
            {
                culled++;
                continue;
            }

            // Opaque casters need no fragment shader, so no textures either.
            view.Draws.Add(caster, opaqueTextures: false);
            draws++;
        }

        var stats = _stats[cascade];
        _stats[cascade] = stats with { Draws = stats.Draws + draws, Culled = stats.Culled + culled };

        CullMeshlets(commands, queue, cascade, view, timer);
    }

    private void CullMeshlets(CommandEncoder commands, Queue queue, i32 cascade, MeshletView view, GpuTimer? timer)
    {
        // Casters between the light and the cascade still cast into it.
        var frustum = new Frustum(_cascades[cascade].ViewProjection).WithoutNear();
        _meshlets.Cull(commands, queue, view, frustum, new Vector4(_cascades[cascade].Direction, 0), null,
            view.Draws.Batches.IsEmpty ? null : timer?.Pass(RenderPassNames.SunShadows));
    }

    private void Draw(RenderPassEncoder pass, i32 cascade, MeshletView view)
    {
        pass.SetBindGroup(0, _casterBindGroups[cascade]);
        _materials.DrawView(pass, view, MeshletPhases.Early, _pipelineFor);
    }

    private void EnsureMaps(u32 size)
    {
        if (_static is not null && _mapSize == size) return;

        _static?.Dispose();
        _live?.Dispose();
        _live = null;
        _sampleLive = false;
        _glass?.Dispose();
        _glass = null;
        _static = new CascadeMaps(_loader, size, "Sun Shadow Map", DepthFormat, TextureUsage.CopySrc);
        _mapSize = size;
        Array.Clear(_staticValid);
        Array.Clear(_glassValid);
    }

    public bool IsUpToDate(IShadowDepthShader shader) => _shader == shader;

    public void Dispose()
    {
        _static?.Dispose();
        _live?.Dispose();
        _glass?.Dispose();
        _noGlass.Dispose();
        foreach (var view in _staticViews) view.Dispose();
        foreach (var view in _glassViews) view.Dispose();
        foreach (var view in _dynamicViews) view.Dispose();
        foreach (var bindGroup in _casterBindGroups) _loader.Retire(bindGroup);
        foreach (var buffer in _casterUniforms) buffer.Dispose();
        _receiverUniforms.Dispose();
        _loader.Retire(ShadowSampler);
        _loader.Retire(GlassSampler);
        _loader.Retire(_opaquePipeline);
        _loader.Retire(_opaqueDoubleSidedPipeline);
        _loader.Retire(_maskedPipeline);
        _loader.Retire(_maskedDoubleSidedPipeline);
        _loader.Retire(_glassPipeline);
        _loader.Retire(_glassDoubleSidedPipeline);
        _loader.Retire(_casterLayout);
    }

    /// <summary>A texture array with a layer per cascade, its array view and a view per layer.</summary>
    private sealed class CascadeMaps : IDisposable
    {
        private readonly ResourceManager _loader;

        public CascadeMaps(ResourceManager loader, u32 size, string label, TextureFormat format, TextureUsage extraUsage)
        {
            _loader = loader;
            Texture = loader.Gpu.Device.CreateTexture(new TextureDescriptor
            {
                Label = label,
                Usage = TextureUsage.RenderAttachment | TextureUsage.TextureBinding | extraUsage,
                Dimension = TextureDimension.D2,
                Size = new Extent3D(size, size, ShadowCascades.MaxCount),
                Format = format,
                MipLevelCount = 1,
                SampleCount = 1,
            });
            ArrayView = Texture.CreateView(View($"{label} - Cascades", TextureViewDimension.D2Array, 0,
                ShadowCascades.MaxCount));
            Layers = new TextureView[ShadowCascades.MaxCount];
            for (var i = 0; i < Layers.Length; i++)
                Layers[i] = Texture.CreateView(View($"{label} - Cascade {i}", TextureViewDimension.D2, (u32)i, 1));

            TextureViewDescriptor View(string label, TextureViewDimension dimension, u32 layer, u32 count) => new()
            {
                Label = label,
                Format = format,
                Dimension = dimension,
                Aspect = TextureAspect.All,
                BaseMipLevel = 0,
                MipLevelCount = 1,
                BaseArrayLayer = layer,
                ArrayLayerCount = count,
            };
        }

        public Texture Texture { get; }
        public TextureView ArrayView { get; }
        public TextureView[] Layers { get; }

        public void Dispose()
        {
            foreach (var layer in Layers) _loader.Retire(layer);
            _loader.Retire(ArrayView);
            _loader.Retire(Texture);
        }
    }
}
