using System.Diagnostics;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Resources;
using Client.Wgsl;
using Common.Assets;
using Common.Ecs;
using GlmSharp;
using Interception;
using WebGpuSharp;

namespace Client.Renderer.Instancing;

/// <summary>
/// What networked entities look like: per (mesh, material) pair of their <see cref="Renderable"/>, the mesh, material
/// and textures from the asset catalog. A look starts loading the first time a draw is created for it, and draws are
/// the built-in cube with the placeholder material until all of it has arrived. Looks follow the catalog: one whose
/// assets changed loads again and replaces the old one when it is complete. <see cref="Version"/> changes when a look
/// arrives or a tool previews another material (<see cref="MaterialPreviews"/>), so the caller knows to create its
/// draws again. Loads run on the thread pool and are published between
/// frames. Use from the render thread only.
/// </summary>
[ExcludeFromInterception]
public sealed class EntityAppearances : IAssetRevisionListener, IDisposable
{
    private readonly ResourceManager _loader;
    private readonly AssetResources? _assets;
    private readonly Dictionary<(AssetId Mesh, AssetId Material), Appearance> _appearances = [];
    private readonly CancellationTokenSource _disposed = new();
    private readonly TimeSpan _unusedGracePeriod;
    private i64 _lastTrimTimestamp;
    private u64 _arrived;

    public EntityAppearances(ResourceManager loader, Scene scene, TimeSpan? unusedGracePeriod = null)
    {
        _loader = loader;
        _assets = scene.Assets;
        _unusedGracePeriod = unusedGracePeriod ?? TimeSpan.FromSeconds(30);
        _assets?.Source.Follow(this);
    }

    /// <summary>Changes whenever a look arrives or a preview changes.</summary>
    public u64 Version => _arrived + (_assets?.Previews.Version ?? 0);

    /// <summary>Number of looks currently cached (for diagnostics and tests).</summary>
    internal i32 CachedCount => _appearances.Count;

    /// <summary>Whether any cached look is currently unused and waiting for its grace period to elapse.</summary>
    internal bool HasUnused { get; private set; }

    /// <summary>Whether any appearance is currently being fetched or uploaded asynchronously.</summary>
    public bool HasLoading
    {
        get
        {
            foreach (var appearance in _appearances.Values)
                if (appearance.Loading) return true;
            return false;
        }
    }

    /// <summary>A draw for entities that look like <paramref name="key"/>; the caller owns it.</summary>
    public PbrInstancedMeshBuffer CreateDraw((AssetId Mesh, AssetId Material) key, ShadowCasting shadows = ShadowCasting.On)
    {
        if (key.Mesh == BuiltInAssets.CapsuleMesh)
        {
            var playerMat = new PbrMaterial(
                baseColorFactor: new vec4(0.22f, 0.72f, 0.85f, 1.0f),
                metallicFactor: 0.05f,
                roughnessFactor: 0.55f,
                occlusionStrength: 1,
                objectId: 0,
                materialId: 0,
                emissiveFactor: new vec3(0),
                normalScale: 1,
                textureFlags: 0,
                alphaCutoff: 0.5f,
                alphaMode: 0,
                pattern: 0,
                patternScale: 0,
                wetness: 0,
                retroreflection: 0);
            return new PbrInstancedMeshBuffer(_loader.DefaultPbrCapsuleMesh.Reference(), playerMat)
            {
                CastsShadows = shadows == ShadowCasting.On,
            };
        }

        var look = Get(key).Look;
        var draw = new PbrInstancedMeshBuffer(look?.Mesh.Reference() ?? _loader.DefaultPbrCubeMesh.Reference(),
            look is null ? PbrMaterials.Placeholder() : default)
        {
            CastsShadows = shadows == ShadowCasting.On,
        };
        if (look is null) return draw;

        ApplyLookMaterial(draw, look, PreviewOf(key));
        return draw;
    }

    /// <summary>
    /// Creates a dedicated deformable draw for one animated entity when its look has finished loading and carries skin
    /// data; returns null while loading or for non-rigged meshes.
    /// </summary>
    public PbrInstancedMeshBuffer? TryCreateSkinnedDraw((AssetId Mesh, AssetId Material) key, ShadowCasting shadows, string label,
        out PbrMesh? restMesh)
    {
        var look = Get(key).Look;
        if (look?.Mesh.Skin is null)
        {
            restMesh = null;
            return null;
        }

        var skinnedMesh = _loader.CreateSkinnedMeshInstance(label, look.Mesh);
        var draw = new PbrInstancedMeshBuffer(skinnedMesh, default) { CastsShadows = shadows == ShadowCasting.On };
        ApplyLookMaterial(draw, look, PreviewOf(key));
        restMesh = look.Mesh.Reference();
        return draw;
    }

    private MaterialData? PreviewOf((AssetId Mesh, AssetId Material) key) =>
        _assets is not null && _assets.Previews.TryGet(key.Material, out var preview) ? preview : null;

    /// <param name="preview">Drawn with the textures that the look has of it, until it has all.</param>
    private static void ApplyLookMaterial(PbrInstancedMeshBuffer draw, Look look, MaterialData? preview)
    {
        var material = preview ?? look.Material;
        draw.Material = PbrMaterials.ToUniform(material, 0, 0);
        var (slots, loaded) = (Slots(material), Slots(look.Material));
        for (var i = 0; i < slots.Length; i++)
            if (look.Textures[i] is null || slots[i] != loaded[i])
                draw.Material.TextureFlags &= ~(SlotBits[i] | SlotBits[i] << PbrMaterials.SecondUvShift);

        draw.DoubleSided = material.DoubleSided;
        draw.BaseColorTexture = look.Textures[0]?.Reference();
        draw.NormalTexture = look.Textures[1]?.Reference();
        draw.MetallicRoughnessTexture = look.Textures[2]?.Reference();
        draw.OcclusionTexture = look.Textures[3]?.Reference();
        draw.EmissiveTexture = look.Textures[4]?.Reference();
    }

    private static readonly u32[] SlotBits =
    [
        PbrMaterials.BaseColorBit, PbrMaterials.NormalBit, PbrMaterials.MetallicRoughnessBit, PbrMaterials.OcclusionBit,
        PbrMaterials.EmissiveBit,
    ];

    /// <summary>In the order of <see cref="Look.Textures"/>.</summary>
    private static TextureRef[] Slots(MaterialData material) =>
    [
        material.BaseColorTexture, material.NormalTexture, material.MetallicRoughnessTexture, material.OcclusionTexture,
        material.EmissiveTexture,
    ];

    private Appearance Get((AssetId Mesh, AssetId Material) key)
    {
        if (_appearances.TryGetValue(key, out var appearance))
        {
            appearance.UnusedSince = null;
            var (wanted, asked) = (PreviewOf(key), appearance.Preview);
            if (wanted is null
                    ? asked is not null
                    : asked is null || !Slots(wanted).SequenceEqual(Slots(asked)) || !PreviewTextures(wanted).SequenceEqual(appearance.PreviewTextures))
            {
                if (appearance.Loading) appearance.ReloadSince ??= Stopwatch.GetTimestamp();
                else if (!key.Mesh.IsEmpty && !key.Material.IsEmpty) StartLoad(key, appearance, Stopwatch.GetTimestamp());
            }

            return appearance;
        }

        _appearances[key] = appearance = new Appearance();
        if (!key.Mesh.IsEmpty && !key.Material.IsEmpty) StartLoad(key, appearance, Stopwatch.GetTimestamp());
        return appearance;
    }

    /// <summary>
    /// Updates which looks are currently referenced by active draws; looks no longer present begin their release grace
    /// period, and looks that reappear before expiry stay cached without reloading.
    /// </summary>
    public void UpdateActive(IReadOnlySet<(AssetId Mesh, AssetId Material)> active, i64? nowTimestamp = null)
    {
        var now = nowTimestamp ?? Stopwatch.GetTimestamp();
        var anyUnused = false;
        foreach (var (key, appearance) in _appearances)
        {
            if (active.Contains(key))
            {
                appearance.UnusedSince = null;
            }
            else
            {
                appearance.UnusedSince ??= now;
                anyUnused = true;
            }
        }

        HasUnused = anyUnused;
    }

    /// <summary>
    /// Disposes and removes cached looks that have remained unused past the grace period. Safe to call every frame;
    /// throttled to at most once per second unless <paramref name="nowTimestamp"/> is explicitly supplied.
    /// </summary>
    public i32 TrimUnused(i64? nowTimestamp = null)
    {
        if (!HasUnused) return 0;
        var now = nowTimestamp ?? Stopwatch.GetTimestamp();
        if (nowTimestamp is null && Stopwatch.GetElapsedTime(_lastTrimTimestamp, now) < TimeSpan.FromSeconds(1))
            return 0;

        _lastTrimTimestamp = now;
        List<(AssetId Mesh, AssetId Material)>? expired = null;
        var anyUnused = false;
        foreach (var (key, appearance) in _appearances)
        {
            if (appearance.UnusedSince is not { } since) continue;
            if (Stopwatch.GetElapsedTime(since, now) >= _unusedGracePeriod)
                (expired ??= []).Add(key);
            else
                anyUnused = true;
        }

        HasUnused = anyUnused;
        if (expired is null) return 0;

        var disposedLook = false;
        foreach (var key in expired)
        {
            if (!_appearances.Remove(key, out var appearance)) continue;
            if (appearance.Look is { } look)
            {
                look.Dispose();
                disposedLook = true;
            }
        }

        if (disposedLook && _assets is { } assets)
            _loader.AfterFrame(assets.Trim);
        return expired.Count;
    }

    public void OnRevision(u64 revision, IReadOnlySet<AssetId>? changed)
    {
        var heardAt = Stopwatch.GetTimestamp();
        _loader.AfterFrame(() => Update(changed, heardAt));
    }

    /// <summary>Loads the looks again that a new revision may have changed, and those that failed before.</summary>
    private void Update(IReadOnlySet<AssetId>? changed, i64 heardAt)
    {
        if (_disposed.IsCancellationRequested) return;
        foreach (var (key, appearance) in _appearances)
        {
            if (key.Mesh.IsEmpty || key.Material.IsEmpty) continue;
            var affected = appearance.Look?.IsAffectedBy(changed) ?? true;
            if (appearance.Loading) appearance.ReloadSince ??= heardAt;
            else if (affected) StartLoad(key, appearance, heardAt);
        }
    }

    private void StartLoad((AssetId Mesh, AssetId Material) key, Appearance appearance, i64 since)
    {
        if (_assets is not { } assets) return;
        appearance.Loading = true;
        var (current, preview) = (appearance.Look, PreviewOf(key));
        appearance.Preview = preview;
        var textures = appearance.PreviewTextures = preview is null ? [] : PreviewTextures(preview);
        _ = Task.Run(() => LoadAsync(assets, key, preview, textures, appearance, current, since, _disposed.Token), CancellationToken.None);
    }

    /// <summary>The textures of a previewed material that a tool shows too, in the order of <see cref="Look.Textures"/>.</summary>
    private AssetEntry?[] PreviewTextures(MaterialData material) =>
        [.. Slots(material).Select(slot => slot.IsEmpty ? null : _assets?.Previews.Texture(slot.Texture))];

    /// <param name="current">What is drawn now; kept when the load fails or finds the same content.</param>
    /// <param name="since">When the look was first needed, or its change heard of.</param>
    private async Task LoadAsync(AssetResources assets, (AssetId Mesh, AssetId Material) key, MaterialData? preview,
        AssetEntry?[] previewTextures, Appearance appearance, Look? current, i64 since, CancellationToken token)
    {
        Look? look = null;
        try
        {
            look = preview is null
                ? await LoadLookAsync(assets, key, current, token)
                : await LoadPreviewAsync(assets, key.Mesh, preview, previewTextures, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e)
        {
            _loader.Logger.LogError(e, "Loading the look of mesh {Mesh} with material {Material} failed; {Fallback}",
                key.Mesh, key.Material, current is null ? "drawing the placeholder" : "keeping the one it has");
        }

        _loader.AfterFrame(() =>
        {
            if (token.IsCancellationRequested ||
                !_appearances.TryGetValue(key, out var live) ||
                !ReferenceEquals(live, appearance))
            {
                look?.Dispose();
                return;
            }

            appearance.Loading = false;
            if (look is not null)
            {
                appearance.Look = look;
                _arrived++;
                if (current is not null)
                {
                    current.Dispose();
                    // The draws of the old look are replaced in the next frame; what only they used is free after it.
                    _loader.AfterFrame(assets.Trim);
                    _loader.Logger.LogInformation(
                        "Entities looking like {Look} swapped to revision {Revision}, {Elapsed:F0} ms after it was heard of",
                        look.Name, look.Revision, Stopwatch.GetElapsedTime(since).TotalMilliseconds);
                }
            }

            if (appearance.ReloadSince is not { } reloadSince) return;
            appearance.ReloadSince = null;
            StartLoad(key, appearance, reloadSince);
        });
    }

    /// <returns>The look at the latest revision, or null if it is the same as <paramref name="current"/>.</returns>
    private static async Task<Look?> LoadLookAsync(AssetResources assets, (AssetId Mesh, AssetId Material) key,
        Look? current, CancellationToken token)
    {
        var closures = await Task.WhenAll(
            assets.Source.LoadAsync(key.Mesh, 0, AssetChannels.Render, AssetResources.IsRenderBlob, token),
            assets.Source.LoadAsync(key.Material, 0, AssetChannels.Render, AssetResources.IsRenderBlob, token));
        if (current is not null && current.HasSameContent(closures)) return null;

        Dictionary<AssetId, AssetEntry> entries = [];
        foreach (var entry in closures.SelectMany(closure => closure.Assets)) entries[entry.Id] = entry;
        AssetEntry meshEntry = entries[key.Mesh], materialEntry = entries[key.Material];
        if (meshEntry.Type != AssetType.Mesh || materialEntry.Type != AssetType.Material)
            throw new InvalidDataException(
                $"Expected a mesh and a material, got {meshEntry.Type} {meshEntry.Name} and {materialEntry.Type} {materialEntry.Name}.");

        var material = assets.Material(materialEntry);
        var mesh = assets.MeshAsync(meshEntry, token);
        Task<AjivaTexture?>[] textures =
        [
            TextureAsync(material.BaseColorTexture), TextureAsync(material.NormalTexture),
            TextureAsync(material.MetallicRoughnessTexture), TextureAsync(material.OcclusionTexture),
            TextureAsync(material.EmissiveTexture),
        ];
        return await AssembleAsync(meshEntry.Name, closures, mesh, material, textures);

        async Task<AjivaTexture?> TextureAsync(TextureRef texture) =>
            texture.IsEmpty ? null : await assets.TextureAsync(entries[texture.Texture], token);
    }

    /// <summary>The mesh with a material that isn't in the catalog, and those of its textures that are or that a tool shows.</summary>
    private async Task<Look> LoadPreviewAsync(AssetResources assets, AssetId meshId, MaterialData material,
        AssetEntry?[] previewTextures, CancellationToken token)
    {
        var closure = await assets.Source.LoadAsync(meshId, 0, AssetChannels.Render, AssetResources.IsRenderBlob, token);
        var entry = closure.Assets.First(asset => asset.Id == meshId);
        if (entry.Type != AssetType.Mesh) throw new InvalidDataException($"Expected a mesh, got {entry.Type} {entry.Name}.");
        return await AssembleAsync(entry.Name, [closure], assets.MeshAsync(entry, token), material,
            [.. Slots(material).Select(TextureAsync)]);

        async Task<AjivaTexture?> TextureAsync(TextureRef texture, i32 slot)
        {
            if (texture.IsEmpty) return null;
            try
            {
                if (previewTextures[slot] is { } shown) return await assets.TextureAsync(shown, token);
                var loaded = await assets.Source.LoadAsync(texture.Texture, 0, AssetChannels.Render, AssetResources.IsRenderBlob, token);
                return await assets.TextureAsync(loaded.Assets.First(asset => asset.Id == texture.Texture), token);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                _loader.Logger.LogInformation(e, "Previewing a material without its texture {Texture}", texture.Texture);
                return null;
            }
        }
    }

    /// <summary>A look once everything is there; what did arrive is released if something fails.</summary>
    private static async Task<Look> AssembleAsync(string name, AssetClosure[] closures, Task<PbrMesh> mesh, MaterialData material,
        Task<AjivaTexture?>[] textures)
    {
        try
        {
            await Task.WhenAll([mesh, .. textures]);
        }
        catch
        {
            if (mesh.IsCompletedSuccessfully) mesh.Result.Dispose();
            foreach (var texture in textures)
                if (texture.IsCompletedSuccessfully) texture.Result?.Dispose();
            throw;
        }

        return new Look(name, closures, mesh.Result, material, [.. textures.Select(texture => texture.Result)]);
    }

    public void Dispose()
    {
        _assets?.Source.Unfollow(this);
        _disposed.Cancel();
        foreach (var appearance in _appearances.Values) appearance.Look?.Dispose();
        _appearances.Clear();
    }

    private sealed class Appearance
    {
        /// <summary>Null until everything has arrived.</summary>
        public Look? Look;

        public bool Loading;

        /// <summary>What the latest load was for; null for the catalog's material.</summary>
        public MaterialData? Preview;

        /// <summary>What a tool showed of <see cref="Preview"/>'s textures when the latest load began.</summary>
        public AssetEntry?[] PreviewTextures = [];

        /// <summary>Set when a revision arrived during a load, which may have missed it: load again after.</summary>
        public i64? ReloadSince;

        /// <summary>Stopwatch timestamp when the last draw referencing this look disappeared; null while in use.</summary>
        public i64? UnusedSince;
    }

    /// <param name="Closures">Of the mesh and the material, as loaded; only of the mesh for a preview.</param>
    /// <param name="Textures">Base color, normal, metallic-roughness, occlusion, emissive; null where unused.</param>
    private sealed record Look(
        string Name,
        AssetClosure[] Closures,
        PbrMesh Mesh,
        MaterialData Material,
        AjivaTexture?[] Textures) : IDisposable
    {
        public u64 Revision => Closures.Max(closure => closure.Revision);

        public bool IsAffectedBy(IReadOnlySet<AssetId>? changed) => Closures.Any(closure => closure.IsAffectedBy(changed));

        public bool HasSameContent(AssetClosure[] closures) =>
            Closures.Length == closures.Length && Closures.Zip(closures).All(pair => pair.First.HasSameContent(pair.Second));

        public void Dispose()
        {
            Mesh.Dispose();
            foreach (var texture in Textures) texture?.Dispose();
        }
    }
}
