using System.Numerics;
using Common.Assets;
using Client.Renderer.Instancing;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Resources;
using Client.WebGpu;
using Client.Wgsl;
using GlmSharp;
using WebGpuSharp;

using System.Diagnostics;

namespace Client.Renderer;

public enum LevelLoadPhase { Loading, Loaded, Failed }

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
    public string? Error { get; init; }
}

/// <summary>
/// The level being rendered. Levels load through the asset catalog in the background and replace the current one
/// when complete; without an <see cref="IAssetSource"/> (no asset server configured) no level loads.
/// </summary>
public class Scene(ResourceManager loader, GpuUploadQueue uploads, IAssetSource? assetSource = null)
{
    private readonly ResourceManager _loader = loader;
    private readonly AssetResources? _assets =
        assetSource is null ? null : new AssetResources(loader, assetSource, uploads);
    private CancellationTokenSource? _levelLoad;

    private RenderableInstanceCollection _instances = new();
    private u64 _version;

    /// <summary>What the renderer draws. Replaced as a whole, from any thread; never changed in place.</summary>
    public RenderableInstanceCollection RenderableInstances => Volatile.Read(ref _instances);

    public u64 Version => Volatile.Read(ref _version);

    /// <summary>The GPU resources made from assets; null without an asset source.</summary>
    public AssetResources? Assets => _assets;

    /// <summary>The latest asset level load; null before the first one.</summary>
    public LevelLoadStatus? AssetLevel { get; private set; }

    public void LoadLevel(string levelName)
    {
        if (_assets is null)
        {
            _loader.Logger.LogWarning("Level {Level} not loaded: no asset server configured", levelName);
            return;
        }

        StartAssetLevelLoad(levelName);
    }

    public void UnloadLevel()
    {
        _levelLoad?.Cancel();
        Replace(new RenderableInstanceCollection());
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
        if (_assets is not null) _loader.Retire(new TrimAssets(_assets));
    }

    private sealed class TrimAssets(AssetResources assets) : IDisposable
    {
        public void Dispose() => assets.Trim();
    }

    /// <summary>The level's asset key is <c>{name}/level</c>, as the cook command writes it.</summary>
    public static AssetId LevelAssetId(string levelName) => AssetId.FromKey($"{levelName.ToLowerInvariant()}/level");

    private void StartAssetLevelLoad(string levelName)
    {
        var load = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _levelLoad, load);
        previous?.Cancel();
        _ = Task.Run(() => LoadAssetLevelAsync(levelName, load.Token), CancellationToken.None);
    }

    private async Task LoadAssetLevelAsync(string levelName, CancellationToken token)
    {
        var assets = _assets!;
        var root = LevelAssetId(levelName);
        var status = new LevelLoadStatus(levelName, root, LevelLoadPhase.Loading, Stopwatch.GetTimestamp());
        AssetLevel = status;
        PbrInstancedMeshBuffer[] opaque = [];
        try
        {
            _loader.Logger.LogInformation("Loading level {Level} ({Root}) from the asset catalog", levelName, root);
            var closure = await assets.Source.LoadAsync(root, 0, AssetChannels.Render, AssetResources.IsRenderBlob, token);
            var entries = closure.Assets.ToDictionary(entry => entry.Id);
            opaque = await CreateStaticSceneAsync(assets, assets.Level(entries[root]), entries, token);
            token.ThrowIfCancellationRequested();

            var collection = new RenderableInstanceCollection();
            collection.OpaqueMeshes.AddRange(opaque);
            collection.TransparentMeshes.AddRange(CreateTransparentCubes());
            collection.GizmoMeshes.Add(CreateGizmoMeshBuffers());
            Replace(collection);
            AssetLevel = status with
            {
                Phase = LevelLoadPhase.Loaded, Duration = Stopwatch.GetElapsedTime(status.StartedAt),
                Revision = closure.Revision, Assets = closure.Assets.Count, Draws = opaque.Length,
            };
            _loader.Logger.LogInformation(
                "Level {Level} revision {Revision}: {Assets} assets, {Draws} mesh draws, {Seconds:0.00} s",
                levelName, closure.Revision, closure.Assets.Count, opaque.Length, AssetLevel?.Duration?.TotalSeconds);
        }
        catch (Exception e)
        {
            foreach (var buffer in opaque) buffer.Dispose();
            if (e is OperationCanceledException && token.IsCancellationRequested)
            {
                if (ReferenceEquals(AssetLevel, status)) AssetLevel = null;
                return;
            }

            AssetLevel = status with
            {
                Phase = LevelLoadPhase.Failed, Duration = Stopwatch.GetElapsedTime(status.StartedAt), Error = e.Message,
            };
            _loader.Logger.LogError(e, "Loading level {Level} from the asset catalog failed", levelName);
        }
    }

    /// <summary>
    /// One instanced draw per (mesh, material) pair of the level. Every mesh and texture is requested before any is
    /// awaited, so the upload queue sees the whole level and its pacing decides how the uploads spread over frames.
    /// </summary>
    private async Task<PbrInstancedMeshBuffer[]> CreateStaticSceneAsync(AssetResources assets, StaticScene level,
        Dictionary<AssetId, AssetEntry> entries, CancellationToken token)
    {
        Dictionary<AssetId, MaterialData> materials = [];
        foreach (var materialId in level.Instances.Select(instance => instance.Material).Distinct())
            materials[materialId] = assets.Material(entries[materialId]);

        var textureIds = materials.Values
            .SelectMany(material => (TextureRef[])[material.BaseColorTexture, material.NormalTexture,
                material.MetallicRoughnessTexture, material.OcclusionTexture, material.EmissiveTexture])
            .Where(texture => !texture.IsEmpty).Select(texture => texture.Texture).Distinct();
        var meshIds = level.Instances.Select(instance => instance.Mesh).Distinct();

        var meshLoad = AcquireAllAsync(meshIds, id => assets.MeshAsync(entries[id], token));
        var textureLoad = AcquireAllAsync(textureIds, id => assets.TextureAsync(entries[id], token));
        try
        {
            await Task.WhenAll(meshLoad, textureLoad);
        }
        catch
        {
            if (meshLoad.IsCompletedSuccessfully) meshLoad.Result.Dispose();
            if (textureLoad.IsCompletedSuccessfully) textureLoad.Result.Dispose();
            throw;
        }

        using var meshes = meshLoad.Result;
        using var textures = textureLoad.Result;
        token.ThrowIfCancellationRequested();

        List<PbrInstancedMeshBuffer> buffers = [];
        try
        {
            var materialIndex = new Dictionary<AssetId, u32>();
            foreach (var group in level.Instances.GroupBy(instance => (instance.Mesh, instance.Material)))
            {
                var (meshId, materialId) = group.Key;
                var material = materials[materialId];
                if (!materialIndex.TryGetValue(materialId, out var index))
                    materialIndex[materialId] = index = (u32)materialIndex.Count + 1;

                var label = entries[meshId].Name;
                var objectId = (u32)buffers.Count + 1;
                var buffer = new PbrInstancedMeshBuffer(meshes.Handles[meshId].Reference(),
                    PbrMaterials.ToUniform(material, index, objectId),
                    _loader.CreateBuffer<PbrGBufferShader.PbrMaterialUniform>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
                        label: $"{label}::ModelUniformBuffer"),
                    _loader.CreateBuffer<PbrGBufferShader.Instance>(BufferUsage.Vertex | BufferUsage.CopyDst, 1,
                        $"{label}::InstanceBuffer"));
                buffers.Add(buffer);
                buffer.DoubleSided = material.DoubleSided;
                buffer.BaseColorTexture = Texture(material.BaseColorTexture);
                buffer.NormalTexture = Texture(material.NormalTexture);
                buffer.MetallicRoughnessTexture = Texture(material.MetallicRoughnessTexture);
                buffer.OcclusionTexture = Texture(material.OcclusionTexture);
                buffer.EmissiveTexture = Texture(material.EmissiveTexture);

                foreach (var placement in group)
                {
                    var instance = new PbrGBufferShader.Instance();
                    instance.SetTransform(placement.Transform);
                    buffer._instanceInfos.Add(instance);
                }
            }

            return [.. buffers];
        }
        catch
        {
            foreach (var buffer in buffers) buffer.Dispose();
            throw;
        }

        AjivaTexture? Texture(TextureRef texture) => texture.IsEmpty ? null : textures.Handles[texture.Texture].Reference();
    }

    /// <summary>Handles acquired together and released together; the draws take their own references.</summary>
    internal sealed class HandleSet<T>(Dictionary<AssetId, T> handles) : IDisposable where T : IDisposable
    {
        public Dictionary<AssetId, T> Handles { get; } = handles;

        public void Dispose()
        {
            foreach (var handle in Handles.Values) handle.Dispose();
        }
    }

    private static async Task<HandleSet<T>> AcquireAllAsync<T>(IEnumerable<AssetId> ids, Func<AssetId, Task<T>> acquire)
        where T : IDisposable
    {
        var loads = ids.ToDictionary(id => id, acquire);
        try
        {
            await Task.WhenAll(loads.Values);
        }
        catch
        {
            foreach (var load in loads.Values)
            {
                if (load.IsCompletedSuccessfully) load.Result.Dispose();
            }

            throw;
        }

        return new HandleSet<T>(loads.ToDictionary(load => load.Key, load => load.Value.Result));
    }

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