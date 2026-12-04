using System.Numerics;
using Common.Assets;
using Client.Renderer.Instancing;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Resources;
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
/// The level being rendered. With an <see cref="IAssetSource"/>, levels load through the asset catalog in the
/// background and replace the current one when complete; without one, Sponza loads from model files.
/// </summary>
public class Scene(ResourceManager loader, ModelHelper modelHelper, IAssetSource? assetSource = null)
{
    private readonly ResourceManager _loader = loader;
    private readonly ModelHelper _modelHelper = modelHelper;
    private readonly AssetResources? _assets = assetSource is null ? null : new AssetResources(loader, assetSource);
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
        if (_assets is not null)
        {
            StartAssetLevelLoad(levelName);
            return;
        }

        // For now, we'll just load the Sponza model regardless of the level name.
        // In the future, we can use a dictionary or other mechanism to map level names to model paths.
        var newCollection = new RenderableInstanceCollection();
        newCollection.OpaqueMeshes.AddRange(CreateModelBuffers("resources/Sponza/Meshes/Sponza_Modular.FBX",
            "Sponza_Modular"));
        newCollection.TransparentMeshes.AddRange(CreateTransparentCubes());
        newCollection.GizmoMeshes.Add(CreateGizmoMeshBuffers());
        Replace(newCollection);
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
            opaque = CreateStaticScene(assets, assets.Level(entries[root]), entries, token);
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
            _loader.Logger.LogInformation("Level {Level} revision {Revision}: {Assets} assets, {Draws} mesh draws",
                levelName, closure.Revision, closure.Assets.Count, opaque.Length);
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

    /// <summary>One instanced draw per (mesh, material) pair of the level.</summary>
    private PbrInstancedMeshBuffer[] CreateStaticScene(AssetResources assets, StaticScene level,
        Dictionary<AssetId, AssetEntry> entries, CancellationToken token)
    {
        Dictionary<AssetId, MaterialData> materials = [];
        List<PbrInstancedMeshBuffer> buffers = [];
        try
        {
            foreach (var group in level.Instances.GroupBy(instance => (instance.Mesh, instance.Material)))
            {
                token.ThrowIfCancellationRequested();
                var (meshId, materialId) = group.Key;
                if (!materials.TryGetValue(materialId, out var material))
                    materials[materialId] = material = assets.Material(entries[materialId]);

                var label = entries[meshId].Name;
                var objectId = (u32)buffers.Count + 1;
                var buffer = new PbrInstancedMeshBuffer(assets.Mesh(entries[meshId]),
                    PbrMaterials.ToUniform(material, (u32)materials.Count, objectId),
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

        AjivaTexture? Texture(TextureRef texture) => texture.IsEmpty ? null : assets.Texture(entries[texture.Texture]);
    }

    public PbrInstancedMeshBuffer[] CreateModelBuffers(string path, string? label = null)
    {
        if (!Path.Exists(path))
        {
            _loader.Logger.LogError("Model file not found at path: {Path}", path);
            return [];
        }
        var (meshDatas, data, root, materials) = _modelHelper.LoadModels(path);

        var buffers = new PbrInstancedMeshBuffer[meshDatas.Count];

        for (var iModel = 0; iModel < meshDatas.Count; iModel++)
        {
            var mdl = meshDatas[iModel];
            var mat = materials.Count > mdl.MaterialIndex ? materials[mdl.MaterialIndex] : null;

            var mesh = _loader.AsyncMeshLoad(path, mdl, label);
            var uniform = ModelHelper.MaterialConverter.ConvertToPbrUniform(mat, (u32)iModel + 1, (u32)mdl.MaterialIndex, false);
            // This path binds only base color, normal and emissive textures.
            uniform.TextureFlags &= PbrMaterials.BaseColorBit | PbrMaterials.NormalBit | PbrMaterials.EmissiveBit;
            var pbrInstancedMeshBuffer = new PbrInstancedMeshBuffer(mesh, uniform,
                _loader.CreateBuffer<PbrGBufferShader.PbrMaterialUniform>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
                    label: $"{label}::ModelUniformBuffer"),
                _loader.CreateBuffer<PbrGBufferShader.Instance>(BufferUsage.Vertex | BufferUsage.CopyDst, 1,
                    $"{label}::InstanceBuffer")
            );
            if (mat is { DiffuseTexture: { } diffuseTexturePath })
                pbrInstancedMeshBuffer.BaseColorTexture = _loader.AsyncTextureLoad(diffuseTexturePath);
            pbrInstancedMeshBuffer.NormalTexture = mat is { NormalTexture: { } normalTexturePath }
                ? _loader.AsyncTextureLoad(normalTexturePath)
                : _loader.DefaultNormal;
            pbrInstancedMeshBuffer.EmissiveTexture = mat is { EmissiveTexture: { } emissiveTexturePath }
                ? _loader.AsyncTextureLoad(emissiveTexturePath)
                : _loader.DefaultEmissive;

            if (mat is { EmissiveCoefficient: { X: > 0, Y: > 0, Z: > 0 } emissiveColor })
                pbrInstancedMeshBuffer.MaterialUniform.EmissiveFactorRef = emissiveColor;

            buffers[iModel] = pbrInstancedMeshBuffer;
        }

        /*PbrGBufferShader.Instance[] cubes = [new()];
        PbrGBufferShader.Instance[] floor = [new()];
        floor[0].SetTransform(Matrix4x4.CreateScale(new Vector3(100, 0.1f, 100)) *
                              Matrix4x4.CreateFromYawPitchRoll(0, 0, 0) *
                              Matrix4x4.CreateTranslation(new Vector3(0, -2, 0)));
        cubes[0].SetTransform(Matrix4x4.Identity);
        buffers[^2] =
            new PbrInstancedMeshBuffer(_loader.DefCube, ModelHelper.PbrMaterialExamples.PolishedChrome(), floor);
        buffers[^1] =
            new PbrInstancedMeshBuffer(generateCubeMesh, ModelHelper.PbrMaterialExamples.WornLeather(), cubes);*/

        // populate instances
        var jobs = new Stack<ModelHelper.SceneNode>();
        jobs.Push(root);

        while (jobs.TryPop(out var node))
        {
            foreach (var meshId in node.Meshes ?? Enumerable.Empty<i32>())
            {
                if (meshId < meshDatas.Count)
                {
                    var instance = new PbrGBufferShader.Instance();
                    instance.SetTransform(node.GlobalTransform * Matrix4x4.CreateScale(0.01f));
                    buffers[meshId]._instanceInfos.Add(instance);
                }
            }

            foreach (var child in node.Children ?? Enumerable.Empty<ModelHelper.SceneNode>())
                jobs.Push(child);
        }

        return buffers;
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

        var transparentTexture = _loader.AsyncTextureLoad("resources/Glass/Red.png");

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