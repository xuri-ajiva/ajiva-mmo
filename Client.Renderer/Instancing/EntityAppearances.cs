using Client.Renderer.PbrRenderer;
using Client.Renderer.Resources;
using Client.Wgsl;
using Common.Assets;
using Common.Ecs;
using Interception;
using WebGpuSharp;

namespace Client.Renderer.Instancing;

/// <summary>
/// What networked entities look like: per (mesh, material) pair of their <see cref="Renderable"/>, the mesh, material
/// and textures from the asset catalog. A look starts loading the first time a draw is created for it, and draws are
/// the built-in cube with the placeholder material until all of it has arrived. <see cref="Version"/> changes when a
/// look arrives, so the caller knows to create its draws again. Loads run on the thread pool and are published
/// between frames. Use from the render thread only.
/// </summary>
[ExcludeFromInterception]
public sealed class EntityAppearances(ResourceManager loader, Scene scene) : IDisposable
{
    private readonly Dictionary<(AssetId Mesh, AssetId Material), Appearance> _appearances = [];
    private readonly CancellationTokenSource _disposed = new();

    /// <summary>Changes whenever a look arrives.</summary>
    public u64 Version { get; private set; }

    /// <summary>A draw for entities that look like <paramref name="key"/>; the caller owns it.</summary>
    public PbrInstancedMeshBuffer CreateDraw((AssetId Mesh, AssetId Material) key)
    {
        var look = Get(key).Look;
        var label = look?.Name ?? "EntityPlaceholder";
        var draw = new PbrInstancedMeshBuffer(look?.Mesh.Reference() ?? loader.DefaultPbrCubeMesh.Reference(),
            look is null ? PbrMaterials.Placeholder() : PbrMaterials.ToUniform(look.Material, 0, 0),
            loader.CreateBuffer<PbrGBufferShader.PbrMaterialUniform>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
                label: $"{label}::ModelUniformBuffer"),
            loader.CreateBuffer<PbrGBufferShader.Instance>(BufferUsage.Vertex | BufferUsage.CopyDst, 1,
                $"{label}::InstanceBuffer"));
        if (look is null) return draw;

        draw.DoubleSided = look.Material.DoubleSided;
        draw.BaseColorTexture = look.Textures[0]?.Reference();
        draw.NormalTexture = look.Textures[1]?.Reference();
        draw.MetallicRoughnessTexture = look.Textures[2]?.Reference();
        draw.OcclusionTexture = look.Textures[3]?.Reference();
        draw.EmissiveTexture = look.Textures[4]?.Reference();
        return draw;
    }

    // PROTOTYPE: looks stay loaded while the client runs, and a failed one is not tried again. A real version
    // releases looks no entity uses any more and reloads when the catalog publishes a new revision (A7).
    private Appearance Get((AssetId Mesh, AssetId Material) key)
    {
        if (_appearances.TryGetValue(key, out var appearance)) return appearance;
        _appearances[key] = appearance = new Appearance();
        if (scene.Assets is { } assets && !key.Mesh.IsEmpty && !key.Material.IsEmpty)
            _ = Task.Run(() => LoadAsync(assets, key, appearance, _disposed.Token), CancellationToken.None);
        return appearance;
    }

    private async Task LoadAsync(AssetResources assets, (AssetId Mesh, AssetId Material) key, Appearance appearance,
        CancellationToken token)
    {
        Look look;
        try
        {
            look = await LoadLookAsync(assets, key, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e)
        {
            loader.Logger.LogError(e, "Loading the look of mesh {Mesh} with material {Material} failed; drawing the placeholder",
                key.Mesh, key.Material);
            return;
        }

        loader.AfterFrame(() =>
        {
            if (token.IsCancellationRequested)
            {
                look.Dispose();
                return;
            }

            appearance.Look = look;
            Version++;
        });
    }

    private static async Task<Look> LoadLookAsync(AssetResources assets, (AssetId Mesh, AssetId Material) key,
        CancellationToken token)
    {
        var closures = await Task.WhenAll(
            assets.Source.LoadAsync(key.Mesh, 0, AssetChannels.Render, AssetResources.IsRenderBlob, token),
            assets.Source.LoadAsync(key.Material, 0, AssetChannels.Render, AssetResources.IsRenderBlob, token));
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

        return new Look(meshEntry.Name, mesh.Result, material, [.. textures.Select(texture => texture.Result)]);

        async Task<AjivaTexture?> TextureAsync(TextureRef texture) =>
            texture.IsEmpty ? null : await assets.TextureAsync(entries[texture.Texture], token);
    }

    public void Dispose()
    {
        _disposed.Cancel();
        foreach (var appearance in _appearances.Values) appearance.Look?.Dispose();
        _appearances.Clear();
    }

    private sealed class Appearance
    {
        /// <summary>Null until everything has arrived.</summary>
        public Look? Look;
    }

    /// <param name="Textures">Base color, normal, metallic-roughness, occlusion, emissive; null where unused.</param>
    private sealed record Look(
        string Name,
        AjivaMesh<PbrGBufferShader.Attributes> Mesh,
        MaterialData Material,
        AjivaTexture?[] Textures) : IDisposable
    {
        public void Dispose()
        {
            Mesh.Dispose();
            foreach (var texture in Textures) texture?.Dispose();
        }
    }
}
