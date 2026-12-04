using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Renderers;
using Client.WebGpu;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Client.Wgsl;
using System.Numerics;
using System.Runtime.CompilerServices;
using Common.Helpers;
using Hexa.NET.ImGui;
using Silk.NET.Maths;
using WebGpuSharp;

namespace Client.Renderer.Resources;

using System;

/// <summary>
/// Creates and caches textures, meshes and buffers, and loads assets on background threads. It is a hosted service and
/// therefore constructed before the GPU exists; <see cref="Gpu"/> is available from <c>StartingAsync</c> on.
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

    /// <inheritdoc cref="GpuRetireQueue.Retire(WebGpuSharp.Buffer)"/>
    public void Retire(WebGpuSharp.Buffer buffer) => retireQueue.Retire(buffer);

    /// <inheritdoc cref="GpuRetireQueue.Retire(Texture)"/>
    public void Retire(Texture texture) => retireQueue.Retire(texture);

    #region Textures

    private List<IAjivaVersionedObject> _internal = [];
    public AjivaTexture DefaultTexture = null!;
    internal AjivaTexture DefaultNormal = null!;
    internal AjivaTexture DefaultRoughness = null!;
    internal AjivaTexture DefaultMetallicRoughnessAo = null!;
    internal AjivaTexture DefaultEmissive = null!;
    internal AjivaMesh<PbrGBufferShader.Attributes> DefaultPbrCubeMesh = null!;
    internal AjivaMesh<WboitAccumShader.Attributes> DefaultTransparentCubeMesh = null!;
    internal AjivaMesh<GizmoShader.Attributes> DefaultGizmoCubeMesh = null!;

    private Task InitDefaultResources()
    {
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

        const i32 cubeVerticesCount = 6 * 4;
        Span<PbrGBufferShader.Attributes> cubeVerticesPbr = stackalloc PbrGBufferShader.Attributes[cubeVerticesCount];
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
            return new PbrGBufferShader.Attributes
            {
                PositionRef = Vector3D.Transform(positions[u], rot).ToSystem(),
                Tex0CoordRef = tex0Coords[u],
                Tex1CoordRef = tex1Coords[u],
                NormalRef = normal,
                TangentRef = new Vector4(tangent, 1)
            };
        });

        Span<WboitAccumShader.Attributes> cubeVerticesWboit = stackalloc WboitAccumShader.Attributes[cubeVerticesCount];
        Span<GizmoShader.Attributes> gizmoCubeVertices = stackalloc GizmoShader.Attributes[cubeVerticesCount];
        for (var i = 0; i < cubeVerticesCount; i++)
        {
            ref var a = ref cubeVerticesPbr[i];
            gizmoCubeVertices[i] = new GizmoShader.Attributes(a.Position, a.Tex0Coord);
            cubeVerticesWboit[i] = new WboitAccumShader.Attributes(a.Position, a.Tex0Coord);
        }

        var defaultPbrCubeMesh = new AjivaMesh<PbrGBufferShader.Attributes>(
            CreateMesh(nameof(DefaultPbrCubeMesh), cubeVerticesPbr, indices));
        var defaultTransparentCubeMesh = new AjivaMesh<WboitAccumShader.Attributes>(
            CreateMesh(nameof(DefaultTransparentCubeMesh), cubeVerticesWboit, indices));
        var defaultGizmoCubeMesh = new AjivaMesh<GizmoShader.Attributes>(
            CreateMesh(nameof(DefaultGizmoCubeMesh), gizmoCubeVertices, indices));

        _internal =
        [
            defaultTexture,
            defaultNormal,
            defaultRoughness,
            defaultMetallicRoughnessAo,
            defaultEmissive,
            defaultTransparentCubeMesh,
            defaultPbrCubeMesh,
            defaultGizmoCubeMesh
        ];
        DefaultTexture = defaultTexture.Clone("defensive_copy");
        DefaultNormal = defaultNormal.Clone("defensive_copy");
        DefaultRoughness = defaultRoughness.Clone("defensive_copy");
        DefaultEmissive = defaultEmissive.Clone("defensive_copy");
        DefaultMetallicRoughnessAo = defaultMetallicRoughnessAo.Clone("defensive_copy");
        DefaultPbrCubeMesh = defaultPbrCubeMesh.Clone("defensive_copy");
        DefaultTransparentCubeMesh = defaultTransparentCubeMesh.Clone("defensive_copy");
        DefaultGizmoCubeMesh = defaultGizmoCubeMesh.Clone("defensive_copy");

        return Task.CompletedTask;
    }

    private readonly SemaphoreSlim _loadSem = new(1, 100);
    private readonly ConcurrentDictionary<string, AjivaTexture> _loadedTextures = new();
    private readonly ConcurrentDictionary<string, AjivaMesh<PbrGBufferShader.Attributes>> _loadedMeshes = new();

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_currentCount")]
    static extern ref i32 SemaphoreSlim_currentCount(SemaphoreSlim semaphore);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_waitCount")]
    static extern ref i32 SemaphoreSlim_waitCount(SemaphoreSlim semaphore);

    public i32 GetLoadsInFlight()
    {
        ref var count = ref SemaphoreSlim_waitCount(_loadSem);
        return count;
    }

    public void UpdateMaxConcurrentLoads(i32 maxConcurrentLoads)
    {
        if (maxConcurrentLoads > 100)
        {
            Logger.LogWarning(
                "Max concurrent loads set to {MaxConcurrentLoads}, which is higher than the default of 100. This may lead to performance issues.",
                maxConcurrentLoads);
            maxConcurrentLoads = 100;
        }

        ref var max = ref SemaphoreSlim_currentCount(_loadSem);
        var diff = maxConcurrentLoads - max;
        if (diff > 0)
        {
            _loadSem.Release(diff);
            Logger.LogInformation("Increased max concurrent loads to {MaxConcurrentLoads}", maxConcurrentLoads);
        }
        else if (diff < 0)
        {
            for (var i = 0; i < -diff; i++)
            {
                _loadSem.Wait();
            }

            Logger.LogInformation("Decreased max concurrent loads to {MaxConcurrentLoads}", maxConcurrentLoads);
        }
        else
        {
            Logger.LogInformation("Max concurrent loads already set to {MaxConcurrentLoads}", maxConcurrentLoads);
        }
    }

    public List<AjivaTexture> GetAllTextures()
    {
        var res = new List<AjivaTexture>(_loadedTextures.Count);
        foreach (var (key, texture) in _loadedTextures.ToArray())
        {
            if (!texture.IsDisposed)
            {
                res.Add(texture);
            }
            else
            {
                _loadedTextures.TryRemove(key, out _);
            }
        }

        return res;
    }

    public AjivaMesh<PbrGBufferShader.Attributes>[] GetAllMeshes()
    {
        var res = new List<AjivaMesh<PbrGBufferShader.Attributes>>(_loadedMeshes.Count);
        foreach (var (key, mesh) in _loadedMeshes.ToArray())
        {
            if (!mesh.IsDisposed)
            {
                res.Add(mesh);
            }
            else
            {
                _loadedMeshes.TryRemove(key, out _);
            }
        }

        return res.ToArray();
    }

    public void AsyncTextureLoad(string path, AjivaTexture target,
        TextureUsage usage = TextureUsage.TextureBinding, string? label = null, u32 mipLevels = 8,
        TextureFormat format = TextureFormat.RGBA8Unorm, TextureAspect aspect = TextureAspect.All)
    {
        start:
        if (!_loadedTextures.TryAdd(path, target))
        {
            var val = _loadedTextures[path];
            if (val.IsDisposed)
            {
                _loadedTextures.TryRemove(path, out _);
                goto start;
            }

            target.Assign(val);
            return;
        }

        // The load holds its own reference: if every handle is released mid-load, dropping it after the swap retires
        // the loaded texture instead of leaking it.
        var data = target.Data;
        data.AddRef();
        StartLoad($"texture {path}", async ct =>
        {
            if (Volatile.Read(ref data.RefCount) <= 1)
            {
                Logger.LogDebug("Skipped loading texture {Path}: no handle references it anymore", path);
                return;
            }

            await LoadTextureAndMips(path, data, usage, label ?? Path.GetFileNameWithoutExtension(path),
                mipLevels, format, aspect, ct);
        }, onCompleted: data.Dispose);
    }

    // Never disposed, so a load requested after StopAsync gets a cancelled token instead of an ObjectDisposedException.
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<Task, byte> _loadsInFlight = new();

    /// <summary>
    /// Runs <paramref name="load"/> on the thread pool once a load slot is free. <see cref="StopAsync"/> cancels
    /// waiting and running loads and waits for them before it disposes what they use. <paramref name="onCompleted"/>
    /// runs once in every case, including when the load never got a slot.
    /// </summary>
    private void StartLoad(string what, Func<CancellationToken, Task> load, Action? onCompleted = null)
    {
        var token = _stopping.Token;
        var task = Task.Run(async () =>
        {
            var acquired = false;
            try
            {
                await _loadSem.WaitAsync(token);
                acquired = true;
                await load(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Logger.LogDebug("Cancelled loading {What}", what);
            }
            catch (Exception e)
            {
                Logger.LogCritical(e, "Failed to load {What}", what);
            }
            finally
            {
                if (acquired) _loadSem.Release();
                onCompleted?.Invoke();
            }
        }, CancellationToken.None);

        // Registered after the add, so the removal can't run before it.
        _loadsInFlight.TryAdd(task, 0);
        task.ContinueWith(t => _loadsInFlight.TryRemove(t, out _), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public AjivaTexture AsyncTextureLoad(string path, TextureUsage usage = TextureUsage.TextureBinding,
        string? label = null, u32 mipLevels = 8, TextureFormat format = TextureFormat.RGBA8Unorm,
        TextureAspect aspect = TextureAspect.All)
    {
        var result = DefaultTexture.Clone(label ?? Path.GetFileNameWithoutExtension(path));
        AsyncTextureLoad(path, result, usage, label, mipLevels, format, aspect);
        return result;
    }

    private async Task LoadTextureAndMips(string path, TextureData target, TextureUsage usage, string label,
        u32 requestedMipLevels, TextureFormat format, TextureAspect aspect, CancellationToken cancellationToken)
    {
        await using var data = new FileStream(FindFile(path), FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var originalImage = await Image.LoadAsync<Rgba32>(data, cancellationToken);

        var extent3D = new Extent3D((u32)originalImage.Width, (u32)originalImage.Height, 1);

        var maxPossibleMipLevels = CalculateMaxMipLevels(extent3D);
        var effectiveMipLevels = Math.Max(1u, Math.Min(requestedMipLevels, maxPossibleMipLevels));

        var tmpTexture = CreateTexture(usage | TextureUsage.CopyDst, label, effectiveMipLevels, extent3D, format,
            aspect);
        target.Swap(tmpTexture);

        var currentLevelImage = originalImage;

        try
        {
            for (u32 mipLevel = 0; mipLevel < effectiveMipLevels; ++mipLevel)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Image<Rgba32> imageToUpload;
                if (mipLevel != 0)
                {
                    var image = currentLevelImage;
                    var nextLevelImage = currentLevelImage.Clone(ctx => ctx.Resize(
                        Math.Max(1, image.Width / 2),
                        Math.Max(1, image.Height / 2),
                        KnownResamplers.Triangle));

                    if (mipLevel > 1)
                    {
                        currentLevelImage.Dispose();
                    }

                    currentLevelImage = nextLevelImage;
                    imageToUpload = currentLevelImage;
                }
                else
                {
                    imageToUpload = originalImage;
                }

                var sizePixels = imageToUpload.Width * imageToUpload.Height; // Size in pixels

                var rent = ArrayPool<Rgba32>.Shared.Rent(sizePixels);
                try
                {
                    imageToUpload.CopyPixelDataTo(rent.AsSpan(0, sizePixels));
                    target.WriteTexture<Rgba32>(rent.AsSpan(0, sizePixels),
                        new Extent3D((u32)imageToUpload.Width, (u32)imageToUpload.Height, 1), mipLevel: mipLevel);
                    Logger.LogTrace("Uploaded mip level {MipLevel} ({MipWidth}x{MipHeight}) for '{Label}'.", mipLevel,
                        imageToUpload.Width, imageToUpload.Height, label ?? path);
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "Error processing/uploading mip level {MipLevel} for '{Label}'.", mipLevel,
                        label ?? path);
                    break;
                }
                finally
                {
                    ArrayPool<Rgba32>.Shared.Return(rent);
                }
            }
        }
        finally
        {
            if (effectiveMipLevels > 1)
            {
                currentLevelImage.Dispose();
            }
        }

        Logger.LogDebug("Successfully loaded texture '{Label}' with {EffectiveMipLevels} mip levels.", label ?? path,
            effectiveMipLevels);
        tmpTexture.Dispose();
    }

    public bool SimpleSyncTextureLoad(string path,
        out TextureData texture,
        TextureUsage usage = TextureUsage.TextureBinding,
        string? label = null,
        TextureFormat format = TextureFormat.RGBA8Unorm, TextureAspect aspect = TextureAspect.All)
    {
        try
        {
            using var data = new FileStream(FindFile(path), FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var originalImage = Image.Load<Rgba32>(data);

            var extent3D = new Extent3D((u32)originalImage.Width, (u32)originalImage.Height, 1);

            texture = CreateTexture(usage | TextureUsage.CopyDst, label ?? Path.GetFileNameWithoutExtension(path),
                1, extent3D, format, aspect);
            var sizePixels = originalImage.Width * originalImage.Height; // Size in pixels

            var rent = ArrayPool<Rgba32>.Shared.Rent(sizePixels);
            try
            {
                originalImage.CopyPixelDataTo(rent.AsSpan(0, sizePixels));
                texture.WriteTexture(rent.AsSpan(0, sizePixels), extent3D, mipLevel: 0);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error processing/uploading texture for '{Label}'.", label ?? path);
                return false;
            }
            finally
            {
                ArrayPool<Rgba32>.Shared.Return(rent);
            }

            return true;
        }
        catch (Exception e)
        {
            Logger.LogCritical(e, "Failed to synchronously load texture {Path}", path);
            throw;
        }
    }

    private string FindFile(string filePath)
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

    private static u32 CalculateMaxMipLevels(Extent3D extent3D) =>
        (u32)MathF.Floor(MathF.Log2(Math.Max(extent3D.Width, extent3D.Height))) + 1;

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

    public AjivaMesh<PbrGBufferShader.Attributes> AsyncMeshLoad(string path, ModelHelper.MeshData mdl,
        string? label = null)
    {
        var result = DefaultPbrCubeMesh.Clone(label ?? Path.GetFileNameWithoutExtension(path));
        AsyncMeshLoad(path, mdl, result, label);
        return result;
    }

    private void AsyncMeshLoad(string path, ModelHelper.MeshData mdl, AjivaMesh<PbrGBufferShader.Attributes> target,
        string? label = null)
    {
        var key = $"{path}_{label}_{mdl.Name}";
        start:
        if (!_loadedMeshes.TryAdd(key, target))
        {
            var val = _loadedMeshes[key];
            if (val.IsDisposed)
            {
                _loadedMeshes.TryRemove(key, out _);
                goto start;
            }

            target.Assign(val);
            return;
        }

        StartLoad($"mesh {path}", ct =>
        {
            // todo array pool?
            var modelVertices = new PbrGBufferShader.Attributes[mdl.Vertices.Length];

            for (var iVertex = 0u; iVertex < mdl.Vertices.Length; iVertex++)
            {
                modelVertices[iVertex].PositionRef = mdl.Vertices[iVertex];
                modelVertices[iVertex].Tex0CoordRef = mdl.TexCoords0[iVertex];
                modelVertices[iVertex].Tex1CoordRef = mdl.TexCoords1[iVertex];
                modelVertices[iVertex].NormalRef = mdl.Normals[iVertex];
                modelVertices[iVertex].TangentRef = new Vector4(mdl.Tangents[iVertex], 1.0f);
            }

            ct.ThrowIfCancellationRequested();
            target.Assign(CreateMesh<PbrGBufferShader.Attributes>(
                $"{label ?? Path.GetFileNameWithoutExtension(path)}::{mdl.Name}",
                modelVertices, mdl.Indices));
            Logger.LogDebug("Loaded mesh {Label} with {VertexCount} vertices and {IndexCount} indices",
                label ?? Path.GetFileNameWithoutExtension(path), mdl.Vertices.Length, mdl.Indices.Length);
            return Task.CompletedTask;
        });
    }

    public MeshData<T> CreateMesh<T>(string label, ReadOnlySpan<T> modelVertices, ReadOnlySpan<u32> indices)
        where T : unmanaged =>
        new(this, label, CreateBuffer(BufferUsage.Vertex | BufferUsage.CopyDst, modelVertices, $"{label}::VertexBuffer"),
            new MeshIndices(CreateBuffer(BufferUsage.Index | BufferUsage.CopyDst, indices, $"{label}::IndexBuffer")));

    public MeshData<T> CreateMesh<T>(string label, ReadOnlySpan<T> modelVertices, ReadOnlySpan<u16> indices)
        where T : unmanaged =>
        new(this, label, CreateBuffer(BufferUsage.Vertex | BufferUsage.CopyDst, modelVertices, $"{label}::VertexBuffer"),
            new MeshIndices(CreateBuffer(BufferUsage.Index | BufferUsage.CopyDst, indices, $"{label}::IndexBuffer")));

    #endregion

    public Task StartingAsync(CancellationToken cancellationToken) => InitDefaultResources();
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        await Task.WhenAll(_loadsInFlight.Keys).WaitAsync(cancellationToken);

        IAjivaVersionedObject[] defensiveCopies =
        [
            DefaultTexture, DefaultNormal, DefaultRoughness, DefaultEmissive, DefaultMetallicRoughnessAo,
            DefaultPbrCubeMesh, DefaultTransparentCubeMesh, DefaultGizmoCubeMesh
        ];
        foreach (var copy in defensiveCopies)
        {
            copy.Dispose();
        }

        foreach (var texture in _internal)
        {
            texture.Dispose();
        }

        _loadSem.Dispose();
        // Do not dispose, as textures in cache, as the cache doesn't ref them
        // foreach (var key in _loadedTextures.Keys.ToArray()) if (_loadedMeshes.TryRemove(key, out var value)) value.Dispose();
        _loadedTextures.Clear();
        _loadedMeshes.Clear();
    }

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public bool IsKnownTextureId(ImTextureID textureId, [NotNullWhen(true)] out AjivaTexture? ajivaTexture)
    {
        foreach (var texture in _loadedTextures.Values)
        {
            if (!texture.View.ImGuiId.Equals(textureId)) continue;
            ajivaTexture = texture;
            return true;
        }

        ajivaTexture = null;
        return false;
    }
}