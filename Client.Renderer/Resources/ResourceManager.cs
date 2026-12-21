using System.Buffers;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Renderers;
using Client.WebGpu;
using Client.Wgsl;
using System.Numerics;
using Common.Helpers;
using GlmSharp;
using Silk.NET.Maths;
using WebGpuSharp;

namespace Client.Renderer.Resources;

using System;

/// <summary>
/// Creates textures, meshes and buffers, and owns the built-in defaults (placeholder textures and cube meshes). Assets
/// come through <see cref="AssetResources"/>. It is a hosted service and therefore constructed before the GPU exists;
/// <see cref="Gpu"/> is available from <c>StartingAsync</c> on.
/// </summary>
public class ResourceManager(GpuContextHost gpuHost, GpuRetireQueue retireQueue, ILogger<ResourceManager> logger)
    : IHostedLifecycleService
{
    public readonly ILogger<ResourceManager> Logger = logger;

    public GpuContext Gpu => gpuHost.Context;

    /// <summary>
    /// Disposes <paramref name="resource"/> in the Retire stage at the end of the frame, after the frame's commands
    /// were submitted. Use it for any GPU object that commands being recorded may still reference. Any thread.
    /// </summary>
    public void Retire(IDisposable resource) => retireQueue.Retire(resource);

    /// <summary>
    /// Runs <paramref name="action"/> on the render thread in the Retire stage, after the frame was submitted and in
    /// order with what was retired before it. Nothing reads scene data there, so that is where draws may change. Any
    /// thread; an exception is logged and doesn't stop the stage.
    /// </summary>
    public void AfterFrame(Action action) => retireQueue.Retire(new FrameAction(action));

    private sealed class FrameAction(Action action) : IDisposable
    {
        public void Dispose() => action();
        public override string ToString() => $"After-frame action {action.Method.Name}";
    }

    /// <inheritdoc cref="GpuRetireQueue.Retire(WebGpuSharp.Buffer)"/>
    public void Retire(WebGpuSharp.Buffer buffer) => retireQueue.Retire(buffer);

    /// <inheritdoc cref="GpuRetireQueue.Retire(Texture)"/>
    public void Retire(Texture texture) => retireQueue.Retire(texture);

    /// <summary>The geometry, instances and materials of every opaque mesh draw; available from <c>StartingAsync</c> on.</summary>
    public SceneBuffers SceneBuffers { get; private set; } = null!;

    #region Textures

    private List<IAjivaVersionedObject> _internal = [];
    public AjivaTexture DefaultTexture = null!;
    internal AjivaTexture DefaultNormal = null!;
    internal AjivaTexture DefaultRoughness = null!;
    internal AjivaTexture DefaultMetallicRoughnessAo = null!;
    internal AjivaTexture DefaultEmissive = null!;
    internal AjivaTexture StainedGlassTexture = null!;
    internal PbrMesh DefaultPbrCubeMesh = null!;
    internal PbrMesh DefaultPbrCapsuleMesh = null!;
    internal AjivaMesh<GizmoVertex> DefaultGizmoCubeMesh = null!;

    /// <summary>The built-in textures, for tools. The handles stay owned by the manager.</summary>
    public IReadOnlyList<AjivaTexture> BuiltInTextures =>
        [DefaultTexture, DefaultNormal, DefaultRoughness, DefaultMetallicRoughnessAo, DefaultEmissive, StainedGlassTexture];

    /// <summary>The built-in meshes' names and GPU sizes, for tools.</summary>
    public IReadOnlyList<(string Name, u64 VertexBytes, u64 IndexBytes)> BuiltInMeshes =>
    [
        (nameof(DefaultPbrCubeMesh), (u64)DefaultPbrCubeMesh.Geometry.Vertices.Count * SceneVertex.Layout.Stride,
            (u64)DefaultPbrCubeMesh.Geometry.MeshletData.Count * sizeof(u32)),
        (nameof(DefaultGizmoCubeMesh), DefaultGizmoCubeMesh.VertexBuffer.Size, DefaultGizmoCubeMesh.Indices.Size),
    ];

    private Task InitDefaultResources()
    {
        SceneBuffers = new SceneBuffers(this);
        var extent3D = new Extent3D(64, 64, 1);
        var tex = CreateTexture(TextureUsage.TextureBinding, "DefaultTexture", 1, extent3D,
            TextureFormat.RGBA8Unorm, TextureAspect.All);

        Span<Rgba32> data = stackalloc Rgba32[(i32)(extent3D.Width * extent3D.Height)];

        //CoolTextureGenerator.GenerateCoolPattern(data, (i32)extent3D.Width, (i32)extent3D.Height);
        ResourceGenerator.GenerateMissingTexture(data, (i32)extent3D.Width, (i32)extent3D.Height);

        tex.WriteTexture<Rgba32>(data, extent3D);
        var defaultTexture = AjivaTexture.FromData(tex);

        var normalTex = CreateTexture(TextureUsage.TextureBinding, "DefaultNormal", 1, extent3D,
            TextureFormat.RGBA8Unorm, TextureAspect.All);
        ResourceGenerator.GenerateNormalMap(data, (i32)extent3D.Width, (i32)extent3D.Height);
        normalTex.WriteTexture<Rgba32>(data, extent3D);
        var defaultNormal = AjivaTexture.FromData(normalTex);

        var roughnessTex = CreateTexture(TextureUsage.TextureBinding, "DefaultRoughness", 1, extent3D,
            TextureFormat.RGBA8Unorm, TextureAspect.All);
        ResourceGenerator.GenerateRoughnessMap(data, (i32)extent3D.Width, (i32)extent3D.Height);
        roughnessTex.WriteTexture<Rgba32>(data, extent3D);
        var defaultRoughness = AjivaTexture.FromData(roughnessTex);

        var emissiveTex = CreateTexture(TextureUsage.TextureBinding, "DefaultEmissive", 1, extent3D,
            TextureFormat.RGBA8Unorm, TextureAspect.All);
        ResourceGenerator.GenerateEmissiveMap(data, (i32)extent3D.Width, (i32)extent3D.Height);
        emissiveTex.WriteTexture<Rgba32>(data, extent3D);
        var defaultEmissive = AjivaTexture.FromData(emissiveTex);

        var metallicRoughnessTex = CreateTexture(TextureUsage.TextureBinding, "DefaultMetallicRoughnessAO", 1,
            extent3D,
            TextureFormat.RGBA8Unorm, TextureAspect.All);
        ResourceGenerator.GenerateMetallicRoughnessAoMap(data, (i32)extent3D.Width, (i32)extent3D.Height);
        metallicRoughnessTex.WriteTexture<Rgba32>(data, extent3D);
        var defaultMetallicRoughnessAo = AjivaTexture.FromData(metallicRoughnessTex);

        var glassExtent = new Extent3D(512, 512, 1);
        var glassTex = CreateTexture(TextureUsage.TextureBinding, "StainedGlass", 1, glassExtent,
            TextureFormat.RGBA8UnormSrgb, TextureAspect.All);
        var glassData = new Rgba32[glassExtent.Width * glassExtent.Height];
        ResourceGenerator.GenerateStainedGlass(glassData, (i32)glassExtent.Width);
        glassTex.WriteTexture<Rgba32>(glassData, glassExtent);
        var stainedGlass = AjivaTexture.FromData(glassTex);

        const i32 cubeVerticesCount = 6 * 4;
        Span<SceneVertex> cubeVerticesPbr = stackalloc SceneVertex[cubeVerticesCount];
        Span<u32> indices = stackalloc u32[6 * 6];
        const f32 tex1Scale = 0;
        ResourceGenerator.GenerateCubeMesh(cubeVerticesPbr, indices, (u, rot, normal, tangent) =>
        {
            ReadOnlySpan<Vector3D<f32>> positions = [new(-1, 1, 1), new(1, 1, 1), new(-1, -1, 1), new(1, -1, 1)];
            ReadOnlySpan<Vector2> tex0Coords = [new(0, 0), new(1, 0), new(0, 1), new(1, 1)];
            ReadOnlySpan<Vector2> tex1Coords =
            [
                new(tex1Scale, tex1Scale), new(1 - tex1Scale, tex1Scale), new(tex1Scale, 1 - tex1Scale),
                new(1 - tex1Scale, 1 - tex1Scale)
            ];
            var position = Vector3D.Transform(positions[u], rot);
            return new SceneVertex
            {
                Position = new vec3(position.X, position.Y, position.Z),
                Tex0Coord = new vec2(tex0Coords[u].X, tex0Coords[u].Y),
                Tex1Coord = new vec2(tex1Coords[u].X, tex1Coords[u].Y),
                Normal = new vec3(normal.X, normal.Y, normal.Z),
                Tangent = new vec4(tangent.X, tangent.Y, tangent.Z, 1),
            };
        });

        Span<GizmoVertex> gizmoCubeVertices = stackalloc GizmoVertex[cubeVerticesCount];
        for (var i = 0; i < cubeVerticesCount; i++)
        {
            ref var a = ref cubeVerticesPbr[i];
            gizmoCubeVertices[i] = new GizmoVertex(a.Position, a.Tex0Coord);
        }

        var defaultPbrCubeMesh = CreatePbrMesh(nameof(DefaultPbrCubeMesh), cubeVerticesPbr, indices);
        var defaultPbrCapsuleMesh = CreateCapsuleMesh(nameof(DefaultPbrCapsuleMesh), radius: 0.3f, halfHeight: 0.6f, segments: 20, rings: 8);
        var defaultGizmoCubeMesh = new AjivaMesh<GizmoVertex>(
            CreateMesh(nameof(DefaultGizmoCubeMesh), gizmoCubeVertices, indices));

        _internal =
        [
            defaultTexture,
            defaultNormal,
            defaultRoughness,
            defaultMetallicRoughnessAo,
            defaultEmissive,
            stainedGlass,
            defaultPbrCubeMesh,
            defaultPbrCapsuleMesh,
            defaultGizmoCubeMesh
        ];
        DefaultTexture = defaultTexture.Clone("defensive_copy");
        DefaultNormal = defaultNormal.Clone("defensive_copy");
        DefaultRoughness = defaultRoughness.Clone("defensive_copy");
        DefaultEmissive = defaultEmissive.Clone("defensive_copy");
        StainedGlassTexture = stainedGlass.Clone("defensive_copy");
        DefaultMetallicRoughnessAo = defaultMetallicRoughnessAo.Clone("defensive_copy");
        DefaultPbrCubeMesh = defaultPbrCubeMesh.Clone("defensive_copy");
        DefaultPbrCapsuleMesh = defaultPbrCapsuleMesh.Clone("defensive_copy");
        DefaultGizmoCubeMesh = defaultGizmoCubeMesh.Clone("defensive_copy");

        return Task.CompletedTask;
    }

    public string FindFile(string filePath)
    {
        // search for a given path, in the following order:
        // 1. filePath
        // 2. resources/filePath
        // 3. resources/**/filePath
        // 4. ../resources/**/filePath
        // 5. ../**/filePath
        if (File.Exists(filePath))
        {
            return filePath;
        }

        var resourcesFile = Path.Combine("resources", filePath);

        if (File.Exists(resourcesFile))
        {
            return resourcesFile;
        }

        var pattern = Path.GetFileName(filePath);
        var directory = Path.GetDirectoryName(filePath);
        var join = Path.Join(directory ?? string.Empty, pattern);

        bool Compare(string testAgainst)
        {
            return testAgainst.EndsWith(join, StringComparison.InvariantCultureIgnoreCase);
        }

        Exception? e = null;
        var errors = 0;
        try
        {
            if (Directory.EnumerateFiles("resources", pattern, SearchOption.AllDirectories)
                    .FirstOrDefault(Compare) is
                { } foundFile)
            {
                return foundFile;
            }
        }
        catch (Exception ex)
        {
            e = ex;
            errors++;
        }

        try
        {
            if (Directory.EnumerateFiles("../resources/", pattern, SearchOption.AllDirectories)
                    .FirstOrDefault(Compare) is
                { } foundFile2)
            {
                return foundFile2;
            }
        }
        catch (Exception ex)
        {
            e = ex;
            errors++;
        }

        try
        {
            if (Directory.EnumerateFiles("..", pattern, SearchOption.AllDirectories)
                    .FirstOrDefault(Compare) is
                { } foundFile3)
            {
                return foundFile3;
            }

            if (Directory.EnumerateFiles("..", pattern, SearchOption.AllDirectories).FirstOrDefault() is { } foundFile4)
            {
                return foundFile4;
            }
        }
        catch (Exception ex)
        {
            e = ex;
            errors++;
        }

        Logger.LogError(e,
            "Failed to find file '{FilePath}' in any of the searched locations. Errors: {Errors}, Checks: 5", filePath,
            errors);

        throw new FileNotFoundException($"File '{filePath}' not found in any of the searched locations.");
    }

    public TextureData CreateTexture(TextureUsage usage, string label, u32 mipLevels, Extent3D extent3D,
        TextureFormat format, TextureAspect aspect)
    {
        var texture = Gpu.Device.CreateTexture(new TextureDescriptor
        {
            Label = label,
            Usage = usage | TextureUsage.CopyDst,
            Dimension = TextureDimension.D2,
            Size = extent3D,
            Format = format,
            MipLevelCount = mipLevels,
            SampleCount = 1,
        });

        TextureView textureView;
        try
        {
            textureView = texture.CreateView(new TextureViewDescriptor
            {
                Label = $"{label} - View",
                Format = format,
                Dimension = TextureViewDimension.D2,
                Aspect = aspect,
                BaseMipLevel = 0,
                MipLevelCount = mipLevels,
                BaseArrayLayer = 0,
                ArrayLayerCount = 1,
            });
        }
        catch
        {
            texture.Destroy();
            texture.Dispose();
            throw;
        }

        Logger.LogDebug("Created texture {Label}", label);
        return new TextureData(this, label, texture, textureView, extent3D, aspect, mipLevels);
    }

    #endregion

    #region Buffer

    public AjivaBuffer<T> CreateBuffer<T>(BufferUsage usage, i32 count, string? label = null)
        where T : unmanaged
    {
        var result = new AjivaBuffer<T>(this, label, default, usage, 0, true);
        result.ResizeWithoutDataPreserve((u64)count);
        Logger.LogDebug("Created buffer {Label} with {Count} items ({Type}).", label, count, typeof(T).Name);
        return result;
    }

    public AjivaBuffer<T> CreateBuffer<T>(BufferUsage usage, ReadOnlySpan<T> data, string? label = null)
        where T : unmanaged
    {
        var result = new AjivaBuffer<T>(this, label, default, usage, 0, true);
        result.ResizeWithoutDataPreserve((u64)data.Length);

        // Queue.WriteBuffer copies the data before it returns, so the span does not have to outlive this call.
        result.QueuedWrite(data, Gpu.Queue);

        Logger.LogDebug("Created buffer {Label} with {Count} items ({Type}).", label, data.Length, typeof(T).Name);
        return result;
    }

    public BufferRange CreateBufferRaw(BufferUsage usage, u64 sizeInBytes, string? label) =>
        new(Gpu.Device.CreateBuffer(new BufferDescriptor { Label = label, Usage = usage, Size = sizeInBytes }), 0,
            sizeInBytes);

    #endregion

    #region Mesh

    public MeshData<T> CreateMesh<T>(string label, ReadOnlySpan<T> modelVertices, ReadOnlySpan<u32> indices)
        where T : unmanaged =>
        new(this, label, CreateBuffer(BufferUsage.Vertex | BufferUsage.CopyDst, modelVertices, $"{label}::VertexBuffer"),
            new MeshIndices(CreateBuffer(BufferUsage.Index | BufferUsage.CopyDst, indices, $"{label}::IndexBuffer")));

    /// <summary>Uploads an opaque mesh into <see cref="SceneBuffers"/>. The caller owns the handle.</summary>
    public PbrMesh CreatePbrMesh(string label, ReadOnlySpan<SceneVertex> vertices, ReadOnlySpan<u32> indices) =>
        CreatePbrMesh(label, vertices, MeshletBuilder.Build(vertices, indices));

    /// <summary>Uploads a mesh cut into meshlets before; <paramref name="meshlets"/> can't be uploaded again.</summary>
    public PbrMesh CreatePbrMesh(string label, ReadOnlySpan<SceneVertex> vertices, MeshletMesh meshlets,
        SkinnedMeshInfo? skin = null) =>
        new(new PbrMeshData(this, label, SceneBuffers.Upload(vertices, meshlets), skin));

    /// <summary>Allocates a dedicated deformable mesh instance backed by <paramref name="restMesh"/>'s topology.</summary>
    public PbrMesh CreateSkinnedMeshInstance(string label, PbrMesh restMesh)
    {
        var skin = restMesh.Skin
                   ?? throw new InvalidOperationException($"Mesh {restMesh.Name} has no skinning data.");
        var geometry = SceneBuffers.AllocateSkinnedInstance(restMesh.Geometry.Vertices.Count, skin.MeshletTemplate);
        return new PbrMesh(new PbrMeshData(this, label, geometry));
    }

    #endregion

    public Task StartingAsync(CancellationToken cancellationToken) => InitDefaultResources();
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private PbrMesh CreateCapsuleMesh(string label, f32 radius, f32 halfHeight, i32 segments, i32 rings)
    {
        var verts = new List<SceneVertex>();
        var idx = new List<u32>();
        var totalRings = rings * 2 + 1;
        for (var r = 0; r <= totalRings; r++)
        {
            var isTop = r <= rings;
            f32 phi;
            f32 yOffset;
            if (isTop)
            {
                phi = MathF.PI * 0.5f * r / rings;
                yOffset = halfHeight;
            }
            else
            {
                phi = MathF.PI * 0.5f + MathF.PI * 0.5f * (r - rings - 1) / rings;
                yOffset = -halfHeight;
            }

            var sinPhi = MathF.Sin(phi);
            var cosPhi = MathF.Cos(phi);
            var v = (f32)r / totalRings;

            for (var s = 0; s <= segments; s++)
            {
                var theta = 2f * MathF.PI * s / segments;
                var cosT = MathF.Cos(theta);
                var sinT = MathF.Sin(theta);
                var nx = sinPhi * cosT;
                var ny = cosPhi;
                var nz = sinPhi * sinT;
                var pos = new vec3(nx * radius, ny * radius + yOffset, nz * radius);
                var nrm = new vec3(nx, ny, nz);
                var tan = new vec4(-sinT, 0, cosT, 1);
                var uv = new vec2((f32)s / segments, v);
                verts.Add(new SceneVertex
                {
                    Position = pos,
                    Tex0Coord = uv,
                    Tex1Coord = uv,
                    Normal = nrm,
                    Tangent = tan,
                });
            }
        }

        var stride = (u32)(segments + 1);
        for (u32 r = 0; r < (u32)totalRings; r++)
        {
            for (u32 s = 0; s < (u32)segments; s++)
            {
                var a = r * stride + s;
                var b = a + stride;
                idx.Add(a);
                idx.Add(a + 1);
                idx.Add(b);
                idx.Add(a + 1);
                idx.Add(b + 1);
                idx.Add(b);
            }
        }

        return CreatePbrMesh(label, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(verts),
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(idx));
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        IAjivaVersionedObject[] defensiveCopies =
        [
            DefaultTexture, DefaultNormal, DefaultRoughness, DefaultEmissive, DefaultMetallicRoughnessAo, StainedGlassTexture,
            DefaultPbrCubeMesh, DefaultPbrCapsuleMesh, DefaultGizmoCubeMesh
        ];
        foreach (var copy in defensiveCopies)
        {
            copy.Dispose();
        }

        foreach (var texture in _internal)
        {
            texture.Dispose();
        }

        SceneBuffers.Dispose();
        return Task.CompletedTask;
    }

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
