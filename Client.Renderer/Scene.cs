using System.Numerics;
using System.Threading.Channels;
using Common.Assets;
using Client.Renderer.Instancing;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Resources;
using Client.WebGpu;
using Client.Wgsl;
using GlmSharp;
using Interception;
using WebGpuSharp;

using System.Diagnostics;

namespace Client.Renderer;

/// <summary>
/// <see cref="Streaming"/>: the level is drawn and its meshes and textures swap in as they upload.
/// <see cref="Failed"/> with draws: the level is drawn, but some assets failed and keep their fallback.
/// </summary>
public enum LevelLoadPhase { Loading, Streaming, Loaded, Failed }

/// <summary>
/// The latest asset level load, for tools. <see cref="StartedAt"/> is a <see cref="Stopwatch"/> timestamp;
/// <see cref="Duration"/> is set once the load ends.
/// </summary>
public sealed record LevelLoadStatus(string Level, AssetId Root, LevelLoadPhase Phase, i64 StartedAt)
{
    public TimeSpan? Duration { get; init; }
    public u64 Revision { get; init; }
    public i32 Assets { get; init; }
    public i32 Draws { get; init; }

    /// <summary>The meshes and textures the level uploads.</summary>
    public i32 Uploads { get; init; }

    public string? Error { get; init; }
}

/// <summary>
/// The level being rendered. Levels load through the asset catalog in the background. A level is drawn as soon as its
/// layout and materials are known: meshes still uploading are drawn as boxes of their bounds (or skipped, see
/// <see cref="DrawPendingMeshes"/>) and textures still uploading leave their slot unsampled, so the material's
/// factors show. Each swaps in between two frames once it has uploaded. The level then follows the catalog: a revision
/// that changes it is loaded next to the one being drawn and replaces it when complete. Without an <see cref="IAssetSource"/> (no
/// asset server configured) no level loads.
/// </summary>
[ExcludeFromInterception]
public class Scene(ResourceManager loader, GpuUploadQueue uploads, IAssetSource? assetSource = null)
{
    private const u32 TextureBits = PbrMaterials.BaseColorBit | PbrMaterials.NormalBit |
                                    PbrMaterials.MetallicRoughnessBit | PbrMaterials.EmissiveBit |
                                    PbrMaterials.OcclusionBit;

    private readonly ResourceManager _loader = loader;
    private readonly AssetResources? _assets =
        assetSource is null ? null : new AssetResources(loader, assetSource, uploads);
    private LevelSession? _level;

    private RenderableInstanceCollection _instances = new();
    private u64 _version;
    private i32 _pendingUploads;

    /// <summary>What the renderer draws. Replaced as a whole, from any thread; changed in place only between frames.</summary>
    public RenderableInstanceCollection RenderableInstances => Volatile.Read(ref _instances);

    public u64 Version => Volatile.Read(ref _version);

    /// <summary>The GPU resources made from assets; null without an asset source.</summary>
    public AssetResources? Assets => _assets;

    /// <summary>The latest asset level load; null before the first one.</summary>
    public LevelLoadStatus? AssetLevel { get; private set; }

    /// <summary>Meshes and textures of the current level that have not swapped in yet.</summary>
    public i32 PendingUploads => Volatile.Read(ref _pendingUploads);

    /// <summary>Draws meshes that are still uploading as the built-in cube stretched to each instance's bounds.</summary>
    public bool DrawPendingMeshes { get; set; } = true;

    public void LoadLevel(string levelName)
    {
        if (_assets is null)
        {
            _loader.Logger.LogWarning("Level {Level} not loaded: no asset server configured", levelName);
            return;
        }

        StartAssetLevelLoad(levelName);
    }

    /// <summary>
    /// Loads a level built in code (a floor, a grid of PBR cubes, the transparent cubes and the gizmo), for hosts
    /// without an asset server.
    /// </summary>
    public void LoadProceduralLevel()
    {
        var newCollection = new RenderableInstanceCollection();
        newCollection.OpaqueMeshes.AddRange(CreateProceduralCubes());
        newCollection.TransparentMeshes.AddRange(CreateTransparentCubes());
        newCollection.GizmoMeshes.Add(CreateGizmoMeshBuffers());
        Replace(newCollection);
    }

    public void UnloadLevel()
    {
        _level?.Cancel();
        Replace(new RenderableInstanceCollection());
    }

    /// <summary>
    /// Unloads the level and loads it again from scratch. The load starts after the unload's trim, so the level's GPU
    /// resources are released and uploaded again instead of reused from the cache.
    /// </summary>
    public void ReloadLevel(string levelName)
    {
        UnloadLevel();
        _loader.AfterFrame(() => LoadLevel(levelName));
    }

    /// <summary>
    /// Makes <paramref name="next"/> the rendered collection. The renderer may be drawing the old one right now, so it
    /// is disposed in the Retire stage after the frame, followed by a trim that frees the asset resources only the old
    /// one used.
    /// </summary>
    private void Replace(RenderableInstanceCollection next)
    {
        var old = Interlocked.Exchange(ref _instances, next);
        Interlocked.Increment(ref _version);
        _loader.Retire(old);
        if (_assets is { } assets) _loader.AfterFrame(assets.Trim);
    }

    /// <summary>The level's asset key is <c>{name}/level</c>, as the cook command writes it.</summary>
    public static AssetId LevelAssetId(string levelName) => AssetId.FromKey($"{levelName.ToLowerInvariant()}/level");

    /// <summary>One level from its load until another replaces it, with the revisions it has yet to look at.</summary>
    private sealed class LevelSession : IAssetRevisionListener
    {
        private readonly CancellationTokenSource _ended = new();

        private readonly Channel<(IReadOnlySet<AssetId>? Changed, i64 HeardAt)> _revisions =
            Channel.CreateUnbounded<(IReadOnlySet<AssetId>?, i64)>(new UnboundedChannelOptions { SingleReader = true });

        public CancellationToken Ended => _ended.Token;
        public ChannelReader<(IReadOnlySet<AssetId>? Changed, i64 HeardAt)> Revisions => _revisions.Reader;

        public void Cancel() => _ended.Cancel();

        public void OnRevision(u64 revision, IReadOnlySet<AssetId>? changed) =>
            _revisions.Writer.TryWrite((changed, Stopwatch.GetTimestamp()));
    }

    /// <param name="Complete">False if some meshes or textures failed and the level is drawn with fallbacks.</param>
    private readonly record struct LoadedLevel(AssetClosure Closure, bool Complete);

    private void StartAssetLevelLoad(string levelName)
    {
        var session = new LevelSession();
        var previous = Interlocked.Exchange(ref _level, session);
        previous?.Cancel();
        _ = Task.Run(() => RunAssetLevelAsync(levelName, session), CancellationToken.None);
    }

    /// <summary>Loads the level, then keeps it at the latest revision until the session ends.</summary>
    private async Task RunAssetLevelAsync(string levelName, LevelSession session)
    {
        var source = _assets!.Source;
        var root = LevelAssetId(levelName);
        source.Follow(session);
        try
        {
            var loaded = await LoadAssetLevelAsync(levelName, session.Ended);
            await foreach (var (changed, heardAt) in session.Revisions.ReadAllAsync(session.Ended))
            {
                if (loaded is { } level)
                {
                    if (level.Closure.IsAffectedBy(changed))
                        loaded = await UpdateAssetLevelAsync(levelName, level, heardAt, session.Ended);
                }
                else if (changed is null || changed.Contains(root))
                {
                    loaded = await LoadAssetLevelAsync(levelName, session.Ended);
                }
            }
        }
        catch (OperationCanceledException) when (session.Ended.IsCancellationRequested)
        {
        }
        finally
        {
            source.Unfollow(session);
        }
    }

    /// <returns>What is drawn now, or null if the level could not be loaded.</returns>
    private async Task<LoadedLevel?> LoadAssetLevelAsync(string levelName, CancellationToken token)
    {
        var assets = _assets!;
        var root = LevelAssetId(levelName);
        var status = new LevelLoadStatus(levelName, root, LevelLoadPhase.Loading, Stopwatch.GetTimestamp());
        AssetLevel = status;
        LoadedLevel? loaded = null;
        try
        {
            _loader.Logger.LogInformation("Loading level {Level} ({Root}) from the asset catalog", levelName, root);
            var resolveStart = Stopwatch.GetTimestamp();
            var closure = await assets.Source.ResolveAsync(root, 0, AssetChannels.Render, token);
            // Fetch only level + material metadata first so draws appear immediately and mesh/texture downloads overlap GPU uploads.
            await assets.Source.FetchAsync(
                closure.Assets
                    .Where(entry => entry.Id == root || entry.Type == AssetType.Material)
                    .SelectMany(entry => entry.Blobs)
                    .Where(AssetResources.IsRenderBlob)
                    .Select(blob => blob.Hash),
                token);
            var resolvedAt = Stopwatch.GetTimestamp();
            var entries = closure.Assets.ToDictionary(entry => entry.Id);
            var level = CreateStaticScene(assets, assets.Level(entries[root]), entries);
            if (token.IsCancellationRequested)
            {
                level.Dispose();
                token.ThrowIfCancellationRequested();
            }

            // Batch-request all remaining mesh/texture blobs in one Want so cold/browser clients stream continuously.
            var prefetch = assets.Source.FetchAsync(
                closure.Assets
                    .Where(entry => entry.Id != root && entry.Type != AssetType.Material)
                    .SelectMany(entry => entry.Blobs)
                    .Where(AssetResources.IsRenderBlob)
                    .Select(blob => blob.Hash),
                token);
            _ = prefetch.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            var uploadCount = level.MeshUsers.Count + level.TextureUsers.Count;
            Volatile.Write(ref _pendingUploads, uploadCount);
            Replace(CreateCollection(level));
            loaded = new LoadedLevel(closure, false);
            status = status with
            {
                Phase = LevelLoadPhase.Streaming, Revision = closure.Revision, Assets = closure.Assets.Count,
                Draws = level.Buffers.Length, Uploads = uploadCount,
            };
            AssetLevel = status;

            var streamStart = Stopwatch.GetTimestamp();
            var failures = await StreamAssetsAsync(assets, level, entries, token);
            AssetLevel = status with
            {
                Phase = failures.Count == 0 ? LevelLoadPhase.Loaded : LevelLoadPhase.Failed,
                Duration = Stopwatch.GetElapsedTime(status.StartedAt),
                Error = failures.Count == 0 ? null : $"{failures.Count} assets failed, first: {failures[0].Message}",
            };
            _loader.Logger.LogInformation(
                "Level {Level} revision {Revision}: {Assets} assets, {Draws} mesh draws, {Uploads} uploads, {Seconds:0.00} s " +
                "(resolve {ResolveMs:F0} ms, scene {SceneMs:F0} ms, stream {StreamMs:F0} ms)",
                levelName, closure.Revision, closure.Assets.Count, level.Buffers.Length, uploadCount,
                AssetLevel?.Duration?.TotalSeconds,
                Stopwatch.GetElapsedTime(resolveStart, resolvedAt).TotalMilliseconds,
                Stopwatch.GetElapsedTime(resolvedAt, streamStart).TotalMilliseconds,
                Stopwatch.GetElapsedTime(streamStart).TotalMilliseconds);
            return new LoadedLevel(closure, failures.Count == 0);
        }
        catch (Exception e)
        {
            if (e is OperationCanceledException && token.IsCancellationRequested)
            {
                if (ReferenceEquals(AssetLevel, status)) AssetLevel = null;
                throw;
            }

            AssetLevel = status with
            {
                Phase = LevelLoadPhase.Failed, Duration = Stopwatch.GetElapsedTime(status.StartedAt), Error = e.Message,
            };
            _loader.Logger.LogError(e, "Loading level {Level} from the asset catalog failed", levelName);
            return loaded;
        }
    }

    /// <summary>
    /// Builds the level at the latest revision next to <paramref name="current"/>, sharing every mesh and texture that
    /// stayed the same, and draws it once everything has uploaded. If that fails, the current one stays.
    /// </summary>
    /// <returns>What is drawn from the next frame on.</returns>
    private async Task<LoadedLevel> UpdateAssetLevelAsync(string levelName, LoadedLevel current, i64 heardAt,
        CancellationToken token)
    {
        var assets = _assets!;
        StaticSceneDraws? level = null;
        try
        {
            var closure = await assets.Source.LoadAsync(current.Closure.Root, 0, AssetChannels.Render,
                AssetResources.IsRenderBlob, token);
            if (current.Complete && closure.HasSameContent(current.Closure))
            {
                if (AssetLevel is { } unchanged) AssetLevel = unchanged with { Revision = closure.Revision };
                return current with { Closure = closure };
            }

            var entries = closure.Assets.ToDictionary(entry => entry.Id);
            level = CreateStaticScene(assets, assets.Level(entries[closure.Root]), entries);
            var next = level;
            await Task.WhenAll(
            [
                .. next.MeshUsers.Select(async users =>
                {
                    using var mesh = await assets.MeshAsync(entries[users.Key], token);
                    SetMesh(users.Value, mesh);
                }),
                .. next.TextureUsers.Select(async users =>
                {
                    using var texture = await assets.TextureAsync(entries[users.Key], token);
                    lock (next) SetTexture(users.Value, texture);
                }),
            ]);

            var changes = closure.Assets.Except(current.Closure.Assets, SameContent.Instance).Count();
            level = null;
            _loader.AfterFrame(() =>
            {
                if (token.IsCancellationRequested)
                {
                    next.Dispose();
                    return;
                }

                Replace(CreateCollection(next));
                var duration = Stopwatch.GetElapsedTime(heardAt);
                AssetLevel = new LevelLoadStatus(levelName, closure.Root, LevelLoadPhase.Loaded, heardAt)
                {
                    Revision = closure.Revision, Assets = closure.Assets.Count, Draws = next.Buffers.Length,
                    Uploads = next.MeshUsers.Count + next.TextureUsers.Count, Duration = duration,
                };
                _loader.Logger.LogInformation(
                    "Level {Level} swapped to revision {Revision}: {Changes} changed assets, {Elapsed:F0} ms after it was heard of",
                    levelName, closure.Revision, changes, duration.TotalMilliseconds);
            });
            return new LoadedLevel(closure, true);
        }
        catch (Exception e)
        {
            level?.Dispose();
            if (e is OperationCanceledException && token.IsCancellationRequested) throw;
            _loader.Logger.LogError(e, "Updating level {Level} failed; keeping revision {Revision}", levelName,
                current.Closure.Revision);
            return current;
        }
    }

    private sealed class SameContent : IEqualityComparer<AssetEntry>
    {
        public static readonly SameContent Instance = new();
        public bool Equals(AssetEntry? x, AssetEntry? y) => x is null ? y is null : y is not null && x.HasSameContent(y);
        public i32 GetHashCode(AssetEntry entry) => entry.Id.GetHashCode();
    }

    private RenderableInstanceCollection CreateCollection(StaticSceneDraws level)
    {
        var collection = new RenderableInstanceCollection();
        collection.OpaqueMeshes.AddRange(level.Buffers);
        collection.TransparentMeshes.AddRange(CreateTransparentCubes());
        collection.GizmoMeshes.Add(CreateGizmoMeshBuffers());
        return collection;
    }

    private enum TextureSlot { BaseColor, Normal, MetallicRoughness, Occlusion, Emissive }

    /// <summary>A level's draws, and which of them each mesh and texture goes into once uploaded.</summary>
    private sealed record StaticSceneDraws(
        PbrInstancedMeshBuffer[] Buffers,
        Dictionary<AssetId, List<(PbrInstancedMeshBuffer Buffer, Matrix4x4[] Transforms)>> MeshUsers,
        Dictionary<AssetId, List<(PbrInstancedMeshBuffer Buffer, TextureSlot Slot)>> TextureUsers) : IDisposable
    {
        public void Dispose()
        {
            foreach (var buffer in Buffers) buffer.Dispose();
        }
    }

    /// <summary>
    /// One instanced draw per (mesh, material) pair of the level, with a placeholder mesh and no textures yet. The
    /// placeholder is the built-in cube stretched to the mesh's bounds, so its instances get box transforms until the
    /// mesh swaps in. The material uniform keeps its texture bits cleared until the texture arrives, so the shader
    /// uses the factors.
    /// </summary>
    private StaticSceneDraws CreateStaticScene(AssetResources assets, StaticScene level,
        Dictionary<AssetId, AssetEntry> entries)
    {
        Dictionary<AssetId, MaterialData> materials = [];
        Dictionary<AssetId, u32> materialIndex = [];
        Dictionary<AssetId, List<(PbrInstancedMeshBuffer, Matrix4x4[])>> meshUsers = [];
        var bounds = level.Meshes.ToDictionary(mesh => mesh.Mesh, mesh => PlaceholderBox(mesh.Min, mesh.Max));
        var meshBounds = level.Meshes.ToDictionary(mesh => mesh.Mesh, mesh => (mesh.Min, mesh.Max));
        Dictionary<AssetId, List<(PbrInstancedMeshBuffer, TextureSlot)>> textureUsers = [];
        List<PbrInstancedMeshBuffer> buffers = [];
        try
        {
            foreach (var group in level.Instances.GroupBy(instance => (instance.Mesh, instance.Material)))
            {
                var (meshId, materialId) = group.Key;
                if (!materials.TryGetValue(materialId, out var material))
                {
                    materials[materialId] = material = assets.Material(entries[materialId]);
                    materialIndex[materialId] = (u32)materialIndex.Count + 1;
                }

                var label = entries[meshId].Name;
                var uniform = PbrMaterials.ToUniform(material, materialIndex[materialId], (u32)buffers.Count + 1);
                uniform.TextureFlags &= ~TextureBits;
                var buffer = new PbrInstancedMeshBuffer(_loader.DefaultPbrCubeMesh.Clone(label), uniform,
                    _loader.CreateBuffer<PbrGBufferShader.PbrMaterialUniform>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
                        label: $"{label}::ModelUniformBuffer"),
                    _loader.CreateBuffer<PbrGBufferShader.Instance>(BufferUsage.Vertex | BufferUsage.CopyDst, 1,
                        $"{label}::InstanceBuffer"));
                buffers.Add(buffer);
                buffer.DoubleSided = material.DoubleSided;
                buffer.MeshPending = true;
                Matrix4x4[] transforms = [.. group.Select(placement => placement.Transform)];
                Users(meshUsers, meshId).Add((buffer, transforms));
                AddTexture(material.BaseColorTexture, TextureSlot.BaseColor);
                AddTexture(material.NormalTexture, TextureSlot.Normal);
                AddTexture(material.MetallicRoughnessTexture, TextureSlot.MetallicRoughness);
                AddTexture(material.OcclusionTexture, TextureSlot.Occlusion);
                AddTexture(material.EmissiveTexture, TextureSlot.Emissive);

                var box = bounds[meshId];
                foreach (var transform in transforms)
                {
                    var instance = new PbrGBufferShader.Instance();
                    instance.SetTransform(box * transform);
                    buffer._instanceInfos.Add(instance);
                }

                buffer.WorldBounds = WorldBox(meshBounds[meshId], transforms);

                void AddTexture(TextureRef texture, TextureSlot slot)
                {
                    if (!texture.IsEmpty) Users(textureUsers, texture.Texture).Add((buffer, slot));
                }
            }

            return new StaticSceneDraws([.. buffers], meshUsers, textureUsers);
        }
        catch
        {
            foreach (var buffer in buffers) buffer.Dispose();
            throw;
        }

        static List<T> Users<T>(Dictionary<AssetId, List<T>> users, AssetId id) =>
            users.TryGetValue(id, out var list) ? list : users[id] = [];
    }

    /// <summary>The world-space box around a model-space box placed at every transform.</summary>
    private static (Vector3 Min, Vector3 Max) WorldBox((Vector3 Min, Vector3 Max) model, Matrix4x4[] transforms)
    {
        var (min, max) = (new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity));
        foreach (var transform in transforms)
        {
            for (var corner = 0; corner < 8; corner++)
            {
                var local = new Vector3((corner & 1) == 0 ? model.Min.X : model.Max.X,
                    (corner & 2) == 0 ? model.Min.Y : model.Max.Y, (corner & 4) == 0 ? model.Min.Z : model.Max.Z);
                var world = Vector3.Transform(local, transform);
                (min, max) = (Vector3.Min(min, world), Vector3.Max(max, world));
            }
        }

        return (min, max);
    }

    /// <summary>
    /// Maps the built-in cube (-1 to 1) onto a mesh's model-space bounds. Flat meshes keep a thin box, so a floor or a
    /// curtain still shows.
    /// </summary>
    private static Matrix4x4 PlaceholderBox(Vector3 min, Vector3 max) =>
        Matrix4x4.CreateScale(Vector3.Max((max - min) / 2, new Vector3(0.005f))) *
        Matrix4x4.CreateTranslation((min + max) / 2);

    /// <summary>
    /// Requests every mesh and texture before awaiting any, so the upload queue sees the whole level and its pacing
    /// decides how the uploads spread over frames. Each one swaps into its draws between two frames. A failed asset
    /// keeps its fallback and is returned; cancellation ends the stream.
    /// </summary>
    private async Task<List<Exception>> StreamAssetsAsync(AssetResources assets, StaticSceneDraws level,
        Dictionary<AssetId, AssetEntry> entries, CancellationToken token)
    {
        List<Task> loads = [];
        foreach (var (meshId, users) in level.MeshUsers)
            loads.Add(SwapInAsync(assets.MeshAsync(entries[meshId], token), mesh =>
            {
                SetMesh(users, mesh);
                foreach (var (buffer, _) in users) buffer.CreateAndWriteBuffers(_loader.Gpu.Queue, _loader);
            }, token));

        foreach (var (textureId, users) in level.TextureUsers)
            loads.Add(SwapInAsync(assets.TextureAsync(entries[textureId], token), texture =>
            {
                SetTexture(users, texture);
                foreach (var buffer in users.Select(user => user.Buffer).Distinct()) buffer.WriteUniform(_loader.Gpu.Queue);
            }, token));

        try
        {
            await Task.WhenAll(loads);
            return [];
        }
        catch when (!token.IsCancellationRequested)
        {
            return [.. loads.Where(load => load.IsFaulted).Select(load => load.Exception!.InnerException!)];
        }
    }

    /// <summary>
    /// Waits for <paramref name="load"/> and runs <paramref name="swapIn"/> between two frames, unless the level was
    /// replaced (its load cancelled) by then. The handle is released after; the draws keep their own references.
    /// </summary>
    private async Task SwapInAsync<T>(Task<T> load, Action<T> swapIn, CancellationToken token) where T : IDisposable
    {
        T handle;
        try
        {
            handle = await load;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Interlocked.Decrement(ref _pendingUploads);
            throw;
        }

        _loader.AfterFrame(() =>
        {
            try
            {
                if (token.IsCancellationRequested) return;
                swapIn(handle);
                Interlocked.Decrement(ref _pendingUploads);
            }
            finally
            {
                handle.Dispose();
            }
        });
    }

    /// <summary>Puts the uploaded mesh in place of the placeholder; the caller writes the buffers.</summary>
    private static void SetMesh(List<(PbrInstancedMeshBuffer Buffer, Matrix4x4[] Transforms)> users,
        AjivaMesh<PbrGBufferShader.Attributes> mesh)
    {
        foreach (var (buffer, transforms) in users)
        {
            var placeholder = buffer.Mesh;
            buffer.Mesh = mesh.Reference();
            buffer.MeshPending = false;
            placeholder.Dispose();
            for (var i = 0; i < transforms.Length; i++) buffer.InstanceInfos[i].SetTransform(transforms[i]);
        }
    }

    /// <summary>Sets the uploaded texture and its bit in the uniforms; the caller writes those.</summary>
    private static void SetTexture(List<(PbrInstancedMeshBuffer Buffer, TextureSlot Slot)> users, AjivaTexture texture)
    {
        foreach (var (buffer, slot) in users) SetTexture(buffer, slot, texture.Reference());
    }

    private static void SetTexture(PbrInstancedMeshBuffer buffer, TextureSlot slot, AjivaTexture texture)
    {
        ref var flags = ref buffer.MaterialUniform.TextureFlags;
        switch (slot)
        {
            case TextureSlot.BaseColor:
                buffer.BaseColorTexture?.Dispose();
                buffer.BaseColorTexture = texture;
                flags |= PbrMaterials.BaseColorBit;
                break;
            case TextureSlot.Normal:
                buffer.NormalTexture?.Dispose();
                buffer.NormalTexture = texture;
                flags |= PbrMaterials.NormalBit;
                break;
            case TextureSlot.MetallicRoughness:
                buffer.MetallicRoughnessTexture?.Dispose();
                buffer.MetallicRoughnessTexture = texture;
                flags |= PbrMaterials.MetallicRoughnessBit;
                break;
            case TextureSlot.Occlusion:
                buffer.OcclusionTexture?.Dispose();
                buffer.OcclusionTexture = texture;
                flags |= PbrMaterials.OcclusionBit;
                break;
            case TextureSlot.Emissive:
                buffer.EmissiveTexture?.Dispose();
                buffer.EmissiveTexture = texture;
                flags |= PbrMaterials.EmissiveBit;
                break;
            default:
                texture.Dispose();
                throw new ArgumentOutOfRangeException(nameof(slot), slot, null);
        }
    }

    private PbrInstancedMeshBuffer[] CreateProceduralCubes()
    {
        var floor = new PbrGBufferShader.Instance();
        floor.SetTransform(Matrix4x4.CreateScale(new Vector3(20, 0.1f, 20)) *
                           Matrix4x4.CreateTranslation(new Vector3(4, -1, 4)));

        const i32 gridSize = 5;
        var cubes = new PbrGBufferShader.Instance[gridSize * gridSize];
        for (var i = 0; i < cubes.Length; i++)
        {
            var position = new Vector3(i % gridSize * 2.5f - 1, 1, i / gridSize * 2.5f - 1);
            cubes[i].SetTransform(Matrix4x4.CreateScale(0.8f) *
                                  Matrix4x4.CreateFromYawPitchRoll(i * 0.4f, 0, 0) *
                                  Matrix4x4.CreateTranslation(position));
        }

        var floorMat = PbrMaterials.Placeholder();
        var cubeMat = new PbrGBufferShader.PbrMaterialUniform(
            baseColorFactor: new vec4(0.85f, 0.85f, 0.9f, 1.0f), metallicFactor: 0.9f, roughnessFactor: 0.2f,
            occlusionStrength: 1, objectId: 12, materialId: 3, emissiveFactor: new vec3(0), normalScale: 1,
            textureFlags: 0, alphaCutoff: 0.5f, alphaMode: 0);
        return
        [
            CreateCubeBuffer(floorMat, "ProceduralFloor", floor),
            CreateCubeBuffer(cubeMat, "ProceduralCubes", cubes),
        ];
    }

    private PbrInstancedMeshBuffer CreateCubeBuffer(PbrGBufferShader.PbrMaterialUniform material, string label,
        params PbrGBufferShader.Instance[] instances) =>
        new(_loader.DefaultPbrCubeMesh, material,
            _loader.CreateBuffer<PbrGBufferShader.PbrMaterialUniform>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
                label: $"{label}::ModelUniformBuffer"),
            _loader.CreateBuffer<PbrGBufferShader.Instance>(BufferUsage.Vertex | BufferUsage.CopyDst, 1,
                $"{label}::InstanceBuffer"),
            instances);

    public OitInstancedMeshBuffer[] CreateTransparentCubes()
    {
        var instances = new WboitAccumShader.Instance[9];
        for (var i = 0; i < 9; i++)
        {
            // make a grid
            var x = i % 3;
            var y = i / 3;
            var position = new Vector3(x * 4, 8, y * 4);
            var rotation = new Vector3(0, 0, 0);
            var scale = new Vector3(2.0f);

            instances[i].SetTransform(Matrix4x4.CreateScale(scale) *
                                      Matrix4x4.CreateFromYawPitchRoll(rotation.X, rotation.Y, rotation.Z) *
                                      Matrix4x4.CreateTranslation(position));
        }

        instances[0].HighlightColor = new vec4(1, 0, 0, 0.5f);
        instances[1].HighlightColor = new vec4(0, 1, 0, 0.5f);
        instances[2].HighlightColor = new vec4(0, 0, 1, 0.5f);
        instances[3].HighlightColor = new vec4(1, 1, 0, 0.5f);
        instances[4].HighlightColor = new vec4(1, 0, 1, 0.5f);
        instances[5].HighlightColor = new vec4(0, 1, 1, 0.5f);
        instances[6].HighlightColor = new vec4(1, 0.5f, 0, 0.5f);
        instances[7].HighlightColor = new vec4(0.5f, 1, 0, 0.5f);
        instances[8].HighlightColor = new vec4(0, 0.5f, 1, 0.5f);


        /*// big cube that is like a floor
        instances[^1].SetTransform(Matrix4x4.CreateScale(new Vector3(100, 100f, 100)) *
                                   Matrix4x4.CreateFromYawPitchRoll(0, 0, 0) *
                                   Matrix4x4.CreateTranslation(new Vector3(0, 0, 0)));*/

        var transparentTexture = _loader.DefaultTexture.Reference();

        return
        [
            new OitInstancedMeshBuffer(_loader.DefaultTransparentCubeMesh,
                new WboitAccumShader.ModelUniform
                {
                    Transform = mat4.Identity, Tex0Color = new vec3(0), ModelId = 0,
                    Tex1Color = new vec3(1, 1, 1)
                },
                _loader.CreateBuffer<WboitAccumShader.ModelUniform>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
                    label: "CreateTransparentCubes::ModelUniformBuffer"),
                _loader.CreateBuffer<WboitAccumShader.Instance>(BufferUsage.Vertex | BufferUsage.CopyDst, 1,
                    "CreateTransparentCubes::InstanceBuffer"),
                instances)
            {
                AlbedoTexture = transparentTexture,
            }
        ];
    }

    private SimpleInstancedMeshBBuffer<GizmoShader.Attributes, GizmoShader.Instance>
        CreateGizmoMeshBuffers()
    {
        var instance = new GizmoShader.Instance();
        instance.SetTransform(Matrix4x4.Identity);
        instance.HighlightColor = new vec4(0, 1, 0, 1);

        return new SimpleInstancedMeshBBuffer<GizmoShader.Attributes, GizmoShader.Instance>(
            _loader.DefaultGizmoCubeMesh,
            _loader.CreateBuffer<GizmoShader.Instance>(BufferUsage.Vertex | BufferUsage.CopyDst, 1,
                "CreateGizmoMeshBuffers::InstanceBuffer"),
            instance);
    }
}