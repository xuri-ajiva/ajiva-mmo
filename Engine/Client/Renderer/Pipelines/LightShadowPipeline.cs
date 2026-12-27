using System.Numerics;
using Engine.Client.Renderer.Culling;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Profiling;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.Shadows;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Interception;
using WebGpuSharp;

namespace Engine.Client.Renderer.Pipelines;

/// <summary>
/// Draws the shadow maps <see cref="LightShadowPool"/> chooses, a cube per light in one array per size, and tells the
/// lit shaders through <see cref="LightData"/> which one belongs to which light.
/// </summary>
/// <remarks>
/// Depth is reversed like the camera's: 1 at the near plane, 0 at the light's reach, so an empty map shadows nothing.
/// </remarks>
[ExcludeFromInterception] // The draw loop is hot: no per-call instrumentation.
internal sealed class LightShadowPipeline : IDisposable
{
    /// <summary>In metres; what is closer to a light casts no shadow, like the bulb around it. Also in the lit shaders.</summary>
    private const f32 Near = 0.05f;

    private const i32 ClassCount = 3; // One binding each in the lit shaders.

    private readonly ResourceManager _loader;
    private readonly IShadowDepthShader _shader;
    private readonly PbrPipeline _materials;
    private readonly MeshletPipeline _meshlets;
    private readonly BindGroupLayout _casterLayout;
    private readonly ShadowCasterPipelines _pipelines;
    private readonly List<Cube> _cubes = [];
    private readonly CasterMotion _motion = new();
    private readonly StaticDraws _staticDraws = new(shaded: false);
    private readonly CubeMaps[] _maps = new CubeMaps[ClassCount];

    private LightShadowPool? _pool; // Null while shadows are off.
    private LightShadows? _settings;
    private f32 _texelError;

    /// <param name="materials">Supplies the scene buffers and material textures (groups 1 and 2).</param>
    /// <param name="meshlets">Culls the casters of each face.</param>
    public LightShadowPipeline(ResourceManager loader, IShadowDepthShader shader, PbrPipeline materials,
        MeshletPipeline meshlets)
    {
        _loader = loader;
        _shader = shader;
        _materials = materials;
        _meshlets = meshlets;
        _casterLayout = shader.CreateBindGroupLayout0(loader.Gpu.Device);
        _pipelines = new ShadowCasterPipelines(loader, shader, materials, _casterLayout, "LightShadow",
            CompareFunction.GreaterEqual, FrontFace.CW);
        Sampler = loader.Gpu.Device.CreateSampler(new SamplerDescriptor
        {
            Label = "Light Shadow Sampler",
            // Linear with a comparison filters the four nearest results: one tap is already 2x2 PCF.
            MagFilter = FilterMode.Linear,
            MinFilter = FilterMode.Linear,
            Compare = CompareFunction.GreaterEqual,
        }) ?? throw new InvalidOperationException("Dawn could not create the light shadow sampler.");
        for (var c = 0; c < ClassCount; c++) _maps[c] = new CubeMaps(loader, 1, 1);
    }

    /// <summary>A comparison sampler for reversed depth.</summary>
    public Sampler Sampler { get; }

    /// <summary>The maps of a class as a cube array, largest first; a single texel while there are none.</summary>
    public TextureView MapView(i32 mapClass) => _maps[mapClass].ArrayView;

    /// <summary>Maps that are still to be drawn after this frame.</summary>
    public i32 Waiting => _pool?.Waiting ?? 0;

    /// <summary>Maps drawn in this frame.</summary>
    public i32 Drawn => _pool?.Draws.Length ?? 0;

    /// <summary>Invalidates all cached point/spot shadow maps (e.g. when switching render worlds).</summary>
    public void Invalidate()
    {
        _pool?.InvalidateAll();
        _staticDraws.Reset();
    }

    /// <summary>Chooses this frame's shadows; <see cref="Apply"/> and <see cref="Draw"/> follow.</summary>
    /// <param name="texelError">See <see cref="MeshDetail"/>.</param>
    public void Update(LightShadows settings, f32 texelError, ReadOnlySpan<ShadowLight> lights,
        IReadOnlyList<PbrInstancedMeshBuffer> staticCasters, bool drawPending,
        IReadOnlyList<PbrInstancedMeshBuffer> dynamicCasters, in Frustum view, Vector3 cameraPosition,
        f32 pixelsPerRadian, f32 deltaTime)
    {
        EnsurePool(settings);
        if (_pool is null) return;

        if (!_staticDraws.Update(staticCasters, drawPending, out var changed) || texelError != _texelError) _pool.InvalidateAll();
        foreach (ref readonly var draw in changed)
            if (!draw.Glass) _pool.Invalidate(draw.Min, draw.Max);
        _texelError = texelError;
        _pool.Invalidate(_motion.Update(dynamicCasters));
        _pool.Update(lights, view, cameraPosition, pixelsPerRadian, deltaTime);
    }

    /// <inheritdoc cref="LightShadowPool.ListDrawn"/>
    public void ListDrawn(List<(ShadowLight Light, u32 FaceSize)> lights)
    {
        lights.Clear();
        _pool?.ListDrawn(lights);
    }

    /// <inheritdoc cref="LightShadowPool.Invalidate(u64)"/>
    public void Invalidate(u64 lightId) => _pool?.Invalidate(lightId);

    /// <summary>Whether the light is darker than it will be, because it waited for its map.</summary>
    public bool IsComingOn(u64 id) => _pool?.Brightness(id) < 1;

    /// <summary>Fills in a light's shadow, and dims it while it waits for its map.</summary>
    public void Apply(u64 id, ref LightData light)
    {
        if (_pool is null) return;
        light.Color *= _pool.Brightness(id);
        if (!_pool.TryGet(id, out var shadow)) return;
        light.ShadowMap = (u32)shadow.Slot.Class + 1;
        light.ShadowIndex = (u32)shadow.Slot.Index;
        light.ShadowStrength = shadow.Strength;
        light.ShadowOriginRef = shadow.DrawnFor.Position;
        light.ShadowReach = Reach(shadow.DrawnFor);
        light.ShadowTexel = 2f / _maps[shadow.Slot.Class].FaceSize;
    }

    /// <summary>Records drawing the maps chosen for this frame.</summary>
    public void Draw(CommandEncoder commands, Queue queue, IReadOnlyList<PbrInstancedMeshBuffer> staticCasters,
        bool drawPending, IReadOnlyList<PbrInstancedMeshBuffer> dynamicCasters, GpuTimer? timer)
    {
        if (_pool is null) return;
        for (var i = 0; i < _pool.Draws.Length; i++)
        {
            if (i == _cubes.Count) _cubes.Add(new Cube(_loader, _shader, _casterLayout, i));
            DrawCube(commands, queue, _cubes[i], _pool.Draws[i], staticCasters, drawPending, dynamicCasters, timer);
        }
    }

    private static void AddCasters(MeshletDrawList list, IReadOnlyList<PbrInstancedMeshBuffer> draws, bool drawPending, in Frustum reached)
    {
        foreach (var draw in draws)
        {
            if (!draw.CastsShadows || draw.Transparent || (draw.MeshPending && !drawPending)) continue;
            if (draw.WorldBounds is var (from, to) && !reached.Intersects(from, to)) continue;
            // Opaque casters need no fragment shader, so no textures either.
            list.Add(draw, opaqueTextures: false);
        }
    }

    /// <remarks>
    /// All faces draw the same list, what the light reaches. Culling for each face would spare the GPU some vertices,
    /// but costs the CPU far more.
    /// </remarks>
    private void DrawCube(CommandEncoder commands, Queue queue, Cube cube, in LightShadowDraw draw,
        IReadOnlyList<PbrInstancedMeshBuffer> staticCasters, bool drawPending,
        IReadOnlyList<PbrInstancedMeshBuffer> dynamicCasters, GpuTimer? timer)
    {
        var light = draw.Light;
        var position = light.Position;
        var reach = new Vector3(Reach(light));
        // Lookups reach a little past what is lit: they move along the normal, and blur.
        var angle = f32.DegreesToRadians(light.OuterAngle + 4);
        var reached = light.OuterAngle < 80
            ? Frustum.Cone(position, light.Direction, angle, Near, Reach(light))
            : Frustum.Box(position - reach, position + reach);
        var draws = cube.View.Draws;
        draws.Clear();
        AddCasters(draws, staticCasters, drawPending, reached);
        AddCasters(draws, dynamicCasters, drawPending: true, reached);
        _meshlets.Cull(commands, queue, cube.View, reached,
            new Vector4(position, 1), LodScale.CubeFace(_maps[draw.Slot.Class].FaceSize, _texelError), null,
            draws.Batches.IsEmpty ? null : timer?.Pass(RenderPassNames.LightShadows));

        for (var face = 0; face < CubeFaces.Count; face++)
        {
            if (light.OuterAngle < 180 && CubeFaces.AngleTo(face, light.Direction) > angle) continue;
            var uniforms = new ShadowDepthShader.CasterUniforms
            {
                LightViewProjectionRef = CubeFaces.ViewProjection(face, position, Near, Reach(light)),
                LeastDepth = f32.MinValue,
            };
            queue.WriteBuffer(cube.Uniforms[face].Buffer, cube.Uniforms[face].OffsetBytes,
                new ReadOnlySpan<ShadowDepthShader.CasterUniforms>(ref uniforms));
            using var pass = commands.BeginRenderPass(new RenderPassDescriptor
            {
                Label = "LightShadow",
                TimestampWrites = timer?.Pass(RenderPassNames.LightShadows),
                ColorAttachments = [],
                DepthStencilAttachment = new RenderPassDepthStencilAttachment
                {
                    View = _maps[draw.Slot.Class].Faces[draw.Slot.Index * CubeFaces.Count + face],
                    DepthLoadOp = LoadOp.Clear,
                    DepthStoreOp = StoreOp.Store,
                    DepthClearValue = 0.0f,
                    StencilReadOnly = true,
                },
            });
            pass.SetBindGroup(0, cube.Groups[face]);
            _materials.DrawView(pass, cube.View, MeshletPhases.Early, _pipelines.For);
        }
    }

    private static f32 Reach(in ShadowLight light) => MathF.Max(light.Radius, 2 * Near);

    private void EnsurePool(LightShadows settings)
    {
        if (_settings == settings) return;
        _settings = settings;
        var pool = LightShadowSettings.For(settings.Enabled ? Math.Max(settings.Lights, 0) : 0);
        // What the device allows in one array; the desktop's usual 2048 layers hold 341 cubes.
        var most = (i32)_loader.Gpu.Device.GetLimits().MaxTextureArrayLayers / CubeFaces.Count - LightShadowPool.SpareMaps;
        pool = pool with
        {
            Classes = [.. pool.Classes.Select(c => c with { Count = Math.Min(c.Count, most) })],
            FadeSeconds = settings.FadeSeconds,
            HoldSeconds = settings.HoldSeconds,
            FacesPerFrame = Math.Max(settings.MapsPerFrame, 1) * LightShadowPool.FacesPerMap,
        };
        if (_pool is not null && _pool.Settings.Classes.SequenceEqual(pool.Classes))
        {
            _pool.Settings = pool;
            return;
        }

        _pool = null;
        for (var c = 0; c < ClassCount; c++)
        {
            var (size, count) = pool.Classes[c];
            (size, count) = count == 0 ? (1, 1) : (size, count + LightShadowPool.SpareMaps);
            if (_maps[c].FaceSize == size && _maps[c].Count == count) continue;
            _maps[c].Dispose();
            _maps[c] = new CubeMaps(_loader, size, count);
        }

        if (pool.Classes.Any(c => c.Count > 0)) _pool = new LightShadowPool(pool);
    }

    public bool IsUpToDate(IShadowDepthShader shader) => _shader == shader;

    public void Dispose()
    {
        foreach (var maps in _maps) maps.Dispose();
        foreach (var cube in _cubes) cube.Dispose();
        _pipelines.Dispose();
        _loader.Retire(_casterLayout);
        _loader.Retire(Sampler);
    }

    /// <summary>What drawing one cube needs; reused by another light every frame.</summary>
    private sealed class Cube : IDisposable
    {
        private readonly ResourceManager _loader;

        public Cube(ResourceManager loader, IShadowDepthShader shader, BindGroupLayout layout, i32 index)
        {
            _loader = loader;
            View = new MeshletView(loader, $"Light Shadow {index}");
            for (var face = 0; face < CubeFaces.Count; face++)
            {
                var uniforms = loader.CreateBuffer<ShadowDepthShader.CasterUniforms>(
                    BufferUsage.Uniform | BufferUsage.CopyDst, 1, $"Light Shadow Caster Uniforms {index}.{face}");
                Uniforms[face] = uniforms;
                Groups[face] = shader.CreateBindGroup0(loader.Gpu.Device, layout, uniforms.Buffer,
                    ubCasterOffset: uniforms.OffsetBytes, ubCasterSize: uniforms.Size);
            }
        }

        public MeshletView View { get; }
        public AjivaBuffer<ShadowDepthShader.CasterUniforms>[] Uniforms { get; } =
            new AjivaBuffer<ShadowDepthShader.CasterUniforms>[CubeFaces.Count];
        public BindGroup[] Groups { get; } = new BindGroup[CubeFaces.Count];

        public void Dispose()
        {
            View.Dispose();
            foreach (var group in Groups) _loader.Retire(group);
            foreach (var uniforms in Uniforms) uniforms.Dispose();
        }
    }

    /// <summary>Cube maps of one size in one texture, with a view of all and one per face.</summary>
    private sealed class CubeMaps : IDisposable
    {
        private readonly ResourceManager _loader;
        private readonly Texture _texture;

        public CubeMaps(ResourceManager loader, u32 faceSize, i32 count)
        {
            (_loader, FaceSize, Count) = (loader, faceSize, count);
            var layers = (u32)(count * CubeFaces.Count);
            _texture = loader.Gpu.Device.CreateTexture(new TextureDescriptor
            {
                Label = $"Light Shadow Maps {faceSize}",
                Usage = TextureUsage.RenderAttachment | TextureUsage.TextureBinding,
                Dimension = TextureDimension.D2,
                Size = new Extent3D(faceSize, faceSize, layers),
                Format = SunShadowPipeline.DepthFormat,
                MipLevelCount = 1,
                SampleCount = 1,
            });
            ArrayView = CreateView(TextureViewDimension.CubeArray, 0, layers);
            Faces = new TextureView[layers];
            for (var i = 0u; i < layers; i++) Faces[i] = CreateView(TextureViewDimension.D2, i, 1);

            TextureView CreateView(TextureViewDimension dimension, u32 layer, u32 views) =>
                _texture.CreateView(new TextureViewDescriptor
                {
                    Label = $"Light Shadow Maps {faceSize} - {layer}",
                    Format = SunShadowPipeline.DepthFormat,
                    Dimension = dimension,
                    Aspect = TextureAspect.All,
                    BaseMipLevel = 0,
                    MipLevelCount = 1,
                    BaseArrayLayer = layer,
                    ArrayLayerCount = views,
                });
        }

        public u32 FaceSize { get; }
        public i32 Count { get; }
        public TextureView ArrayView { get; }
        public TextureView[] Faces { get; }

        public void Dispose()
        {
            foreach (var face in Faces) _loader.Retire(face);
            _loader.Retire(ArrayView);
            _loader.Retire(_texture);
        }
    }
}
