using System.Numerics;
using Engine.Common.Core.Assets;
using MemoryPack;

namespace Engine.Server.Core.Assets.Cooking;

/// <param name="KeyPrefix">Starts every asset key, so two sources never share ids, for example <c>sponza</c>.</param>
/// <param name="Layout">The vertex layout meshes are written in: the shader's generated <c>AttributesLayout</c>.</param>
/// <param name="Scale">Applied to every instance, for example 0.01 for centimetres.</param>
/// <param name="TextureKeyPrefix">
/// Starts texture keys instead of <paramref name="KeyPrefix"/>, so models cooked in one session share the images they
/// have in common.
/// </param>
public sealed record ModelCookOptions(string KeyPrefix, VertexLayout Layout, f32 Scale = 1f,
    TextureCookOptions? Textures = null, string? TextureKeyPrefix = null, bool TreatWarningsAsErrors = false);

/// <summary>What <see cref="ModelCooker.Cook"/> made from a model.</summary>
/// <param name="Scene">The model's static instances and local mesh bounds, reusable by <see cref="LevelCooker"/>.</param>
/// <param name="Meshes">In mesh index order; several meshes can share a name.</param>
/// <param name="Materials">By material name.</param>
/// <param name="Animations">Cooked skeletal animation clips in clip index order.</param>
public sealed record CookedModel(
    AssetId Level,
    StaticScene Scene,
    IReadOnlyList<(string Name, AssetId Id)> Meshes,
    IReadOnlyDictionary<string, AssetId> Materials,
    IReadOnlyList<(string Name, AssetId Id)>? Animations = null)
{
    public IReadOnlyList<(string Name, AssetId Id)> AnimationClips => Animations ?? [];
}

/// <summary>
/// Cooks one model file into assets: a texture per used image, a material per used material, a mesh (render and
/// collision blob) per mesh, and a level holding every instance. Materials take their textures and parameters from a
/// Unity HDRP material of the same name when a <see cref="UnityMaterialLibrary"/> has one, otherwise from the model.
/// </summary>
public sealed class ModelCooker(CookSession session, SourceFiles files, UnityMaterialLibrary? unity, ILogger logger)
{
    private readonly HashSet<AssetId> _cutoutTextures = [];

    /// <param name="cookMaterial">Cooks a material file that the model names, given the model's folder.</param>
    public CookedModel Cook(string modelPath, ModelCookOptions options, Func<string, string?, AssetId>? cookMaterial = null)
    {
        var modelDirectory = Path.GetDirectoryName(Path.GetFullPath(modelPath))!;
        CheckObjMaterialLibraries(modelPath, modelDirectory, options);

        var model = ModelImporter.Import(modelPath, options.Scale);
        logger.LogInformation(
            "Imported {Model}: {Meshes} meshes, {Materials} materials, {Instances} instances, {Animations} animations",
            modelPath, model.Meshes.Count, model.Materials.Count, model.Instances.Count, model.AnimationClips.Count);

        var materials = new Dictionary<i32, AssetId>();
        var meshes = new AssetId[model.Meshes.Count];
        for (var i = 0; i < model.Meshes.Count; i++)
        {
            meshes[i] = CookMesh(model.Meshes[i], i, options);
            var material = model.MeshMaterials[i];
            if (!materials.ContainsKey(material))
                materials[material] = model.Materials[material].MaterialFile is { } file
                    ? (cookMaterial ?? throw new InvalidDataException($"{modelPath} names the material {file}, but is cooked by itself."))(file, modelDirectory)
                    : CookMaterial(model.Materials[material], modelDirectory, options);
        }

        List<(string Name, AssetId Id)> animations = new(model.AnimationClips.Count);
        for (var i = 0; i < model.AnimationClips.Count; i++)
        {
            var clip = model.AnimationClips[i];
            animations.Add((clip.Name, CookAnimation(clip, i, options)));
        }

        StaticMeshInstance[] instances = [.. model.Instances.Select(instance => new StaticMeshInstance(
            meshes[instance.Mesh], materials[model.MeshMaterials[instance.Mesh]], instance.Transform))];
        var level = AssetId.FromKey($"{options.KeyPrefix}/level");
        StaticMeshBounds[] bounds = [.. model.Instances.Select(instance => instance.Mesh).Distinct().Select(index =>
        {
            var (min, max) = MeshCooker.Bounds(model.Meshes[index]);
            return new StaticMeshBounds(meshes[index], min, max);
        })];
        var staticScene = new StaticScene(instances, bounds);
        var boundsByMesh = bounds.ToDictionary(b => b.Mesh, b => (b.Min, b.Max));
        var renderData = new LevelRenderData(staticScene, Environment: null, Lights: [], Probes: [], Zones: [],
            SubLevels: []);
        var colliders = new LevelColliderInstance[instances.Length];
        for (var i = 0; i < instances.Length; i++)
        {
            var inst = instances[i];
            var (worldMin, worldMax) = TransformBounds(boundsByMesh[inst.Mesh], inst.Transform);
            colliders[i] = new LevelColliderInstance(inst.Mesh, inst.Transform, worldMin, worldMax);
        }

        var collisionData = new LevelCollisionData([], colliders, []);
        var logicData = new LevelLogicData([], [], [], new Dictionary<string, AssetId>(), []);
        if (!session.Keeps(level))
            session.Add(new AssetEntry(level, AssetType.Level, options.KeyPrefix,
                [
                    session.WriteBlob(AssetChannels.Render, 0, MemoryPackSerializer.Serialize(renderData)),
                    session.WriteBlob(AssetChannels.Collision, 0, MemoryPackSerializer.Serialize(collisionData)),
                    session.WriteBlob(AssetChannels.Logic, 0, MemoryPackSerializer.Serialize(logicData)),
                ],
                [
                    .. meshes.Distinct().Select(m => new AssetDependency(m, AssetChannels.Render | AssetChannels.Collision)),
                    .. materials.Values.Distinct().Select(m => new AssetDependency(m, AssetChannels.Render)),
                ]));
        Dictionary<string, AssetId> materialsByName = [];
        foreach (var (index, id) in materials) materialsByName[model.Materials[index].Name] = id;
        return new CookedModel(level, staticScene, [.. model.Meshes.Select((mesh, i) => (mesh.Name, meshes[i]))],
            materialsByName, animations);
    }

    internal static AssetId MeshId(string keyPrefix, i32 index, string name) => AssetId.FromKey($"{keyPrefix}/mesh/{index}/{name}");

    internal static AssetId MaterialId(string keyPrefix, string name) => AssetId.FromKey($"{keyPrefix}/material/{name}");

    internal static (Vector3 Min, Vector3 Max) TransformBounds((Vector3 Min, Vector3 Max) local, Matrix4x4 transform)
    {
        var min = new Vector3(f32.PositiveInfinity);
        var max = new Vector3(f32.NegativeInfinity);
        for (var corner = 0; corner < 8; corner++)
        {
            var point = new Vector3(
                (corner & 1) == 0 ? local.Min.X : local.Max.X,
                (corner & 2) == 0 ? local.Min.Y : local.Max.Y,
                (corner & 4) == 0 ? local.Min.Z : local.Max.Z);
            var world = Vector3.Transform(point, transform);
            min = Vector3.Min(min, world);
            max = Vector3.Max(max, world);
        }

        return (min, max);
    }

    private AssetId CookMesh(MeshSource mesh, i32 index, ModelCookOptions options)
    {
        var id = MeshId(options.KeyPrefix, index, mesh.Name);
        if (session.Keeps(id)) return id;
        var (coarse, detail) = MeshCooker.CookRender(mesh, options.Layout);
        List<AssetBlob> blobs =
        [
            session.WriteBlob(AssetChannels.Render, options.Layout.Hash, coarse),
            session.WriteBlob(AssetChannels.Collision, 0, MeshCooker.CookCollision(mesh)),
        ];
        if (detail is not null)
            blobs.Add(session.WriteBlob(AssetChannels.Render, MeshBlobHeader.DetailVariant(options.Layout.Hash), detail));
        if (mesh.Skin is { } skin)
            blobs.Add(session.WriteBlob(AssetChannels.Render | AssetChannels.Logic, MeshSkinData.BlobVariant,
                MemoryPackSerializer.Serialize(skin)));

        session.Add(new AssetEntry(id, AssetType.Mesh, mesh.Name, blobs, []));
        return id;
    }

    private AssetId CookAnimation(AnimationClipData clip, i32 index, ModelCookOptions options)
    {
        var id = AssetId.FromKey($"{options.KeyPrefix}/animation/{index}/{clip.Name}");
        if (session.Keeps(id)) return id;
        session.Add(new AssetEntry(id, AssetType.SkeletalAnimation, clip.Name,
            [session.WriteBlob(AssetChannels.Render | AssetChannels.Logic, 0, MemoryPackSerializer.Serialize(clip))],
            []));
        return id;
    }

    private AssetId CookMaterial(ImportedMaterial imported, string modelDirectory, ModelCookOptions options)
    {
        var id = MaterialId(options.KeyPrefix, imported.Name);
        if (session.Keeps(id)) return id;
        var data = unity?.Find(imported.Name) is { } hdrp
            ? FromUnity(hdrp, options)
            : FromModel(imported, modelDirectory, options);

        session.Add(new AssetEntry(id, AssetType.Material, imported.Name,
            [session.WriteBlob(AssetChannels.Render, 0, MemoryPackSerializer.Serialize(data))],
            [.. data.Textures.Select(texture => new AssetDependency(texture, AssetChannels.Render))]));
        return id;
    }

    private MaterialData FromModel(ImportedMaterial material, string modelDirectory, ModelCookOptions options)
    {
        logger.LogInformation("Material {Material}: no Unity material, using the model's", material.Name);
        var baseColor = Texture(material.BaseColorTexture, modelDirectory, TextureKind.Color,
            material.Transparent ? CutAt(options, null) : options);
        // Formats like OBJ carry no alpha mode or sidedness; a base colour with cut-outs is foliage or a fence card,
        // seen from both sides.
        var cutout = _cutoutTextures.Contains(baseColor);
        // Not glTF's defaults (fully metallic and rough): a model without PBR data is most likely a plain dielectric.
        return MaterialData.Default with
        {
            BaseColorFactor = material.BaseColor,
            BaseColorTexture = baseColor,
            AlphaMode = material.Transparent ? AlphaMode.Blend : cutout ? AlphaMode.Mask : AlphaMode.Opaque,
            DoubleSided = cutout,
            MetallicFactor = material.Metallic ?? 0,
            RoughnessFactor = material.Roughness ?? 0.5f,
            MetallicRoughnessTexture = Texture(material.MetallicRoughnessTexture, modelDirectory, TextureKind.Data, options),
            NormalTexture = Texture(material.NormalTexture, modelDirectory, TextureKind.Normal, options),
        };
    }

    private MaterialData FromUnity(UnityMaterial material, ModelCookOptions options)
    {
        var data = MaterialData.Default with
        {
            BaseColorFactor = material.BaseColor,
            BaseColorTexture = Texture(material.BaseColorMap, null, TextureKind.Color, CutAt(options,
                material.AlphaCutoffEnabled ? material.AlphaCutoff : material.Transparent ? null : TextureCookOptions.Default.AlphaCutoff)),
            MetallicFactor = material.Metallic,
            RoughnessFactor = 1 - material.Smoothness,
            NormalTexture = Texture(material.NormalMap, null, TextureKind.Normal, options),
            NormalScale = material.NormalScale,
            EmissiveTexture = Texture(material.EmissiveColorMap, null, TextureKind.Color, options),
            AlphaMode = material.AlphaCutoffEnabled ? AlphaMode.Mask : material.Transparent ? AlphaMode.Blend : AlphaMode.Opaque,
            AlphaCutoff = material.AlphaCutoff,
            DoubleSided = material.DoubleSided,
        };

        // HDRP stores HDR emission in the colour; glTF keeps the factor in 0..1 and scales it by the strength.
        var emissivePeak = MathF.Max(material.EmissiveColor.X, MathF.Max(material.EmissiveColor.Y, material.EmissiveColor.Z));
        data = emissivePeak > 1
            ? data with { EmissiveFactor = material.EmissiveColor / emissivePeak, EmissiveStrength = emissivePeak }
            : data with { EmissiveFactor = material.EmissiveColor };

        if (material.MaskMap is not { } mask) return data;

        // One ORM texture serves both slots; the remap ranges are baked in, so the factors become 1.
        var orm = OrmFromMask(mask, material, options);
        return data with
        {
            MetallicFactor = 1,
            RoughnessFactor = 1,
            MetallicRoughnessTexture = orm,
            OcclusionTexture = orm,
        };
    }

    private static ModelCookOptions CutAt(ModelCookOptions options, f32? alphaCutoff) =>
        options with { Textures = (options.Textures ?? TextureCookOptions.Default) with { AlphaCutoff = alphaCutoff } };

    private AssetId Texture(string? path, string? relativeTo, TextureKind kind, ModelCookOptions options)
    {
        if (path is null) return default;
        if (files.Resolve(path, relativeTo) is not { } file)
        {
            Warn(options, $"Texture '{path}' not found below '{files.Root}'; the slot stays empty.");
            return default;
        }

        return CookTextureFile(file, kind, options);
    }

    /// <exception cref="InvalidDataException">There is no such file in the source folder.</exception>
    internal AssetId CookTextureFile(string path, string relativeTo, TextureKind kind, ModelCookOptions options) =>
        CookTextureFile(files.Resolve(path, relativeTo)
                        ?? throw new InvalidDataException($"Texture '{path}' not found below '{files.Root}'."), kind, options);

    private AssetId CookTextureFile(string file, TextureKind kind, ModelCookOptions options)
    {
        var alpha = (options.Textures ?? TextureCookOptions.Default).AlphaCutoff switch
        {
            _ when kind != TextureKind.Color => "",
            null => "(blended)",
            var cutoff when cutoff == TextureCookOptions.Default.AlphaCutoff => "",
            { } cutoff => FormattableString.Invariant($"({cutoff})"),
        };
        return CookTexture($"{options.TextureKeyPrefix ?? options.KeyPrefix}/texture/{files.Relative(file)}#{kind}{alpha}",
            file, kind, options, _ => { });
    }

    private void CheckObjMaterialLibraries(string modelPath, string modelDirectory, ModelCookOptions options)
    {
        if (!Path.GetExtension(modelPath).Equals(".obj", StringComparison.OrdinalIgnoreCase))
            return;

        foreach (var rawLine in File.ReadLines(modelPath))
        {
            var line = rawLine.AsSpan().TrimStart();
            if (!line.StartsWith("mtllib", StringComparison.OrdinalIgnoreCase))
                continue;
            if (line.Length <= 6 || !char.IsWhiteSpace(line[6]))
                continue;

            var lib = line[6..].Trim().ToString();
            if (lib.Length == 0) continue;

            var resolved = Path.Combine(modelDirectory, lib);
            if (!File.Exists(resolved))
                Warn(options, $"Material file '{lib}' referenced by '{modelPath}' was not found in '{modelDirectory}'.");
        }
    }

    private void Warn(ModelCookOptions options, string message)
    {
        if (options.TreatWarningsAsErrors)
            throw new InvalidDataException(message);
        logger.LogWarning("{Warning}", message);
    }

    private AssetId OrmFromMask(string mask, UnityMaterial material, ModelCookOptions options)
    {
        var (metal, smooth, ao) = (material.MetallicRemap, material.SmoothnessRemap, material.AORemap);
        var key = FormattableString.Invariant(
            $"{options.TextureKeyPrefix ?? options.KeyPrefix}/texture/{files.Relative(mask)}#Orm({metal.X},{metal.Y};{smooth.X},{smooth.Y};{ao.X},{ao.Y})");
        return CookTexture(key, mask, TextureKind.Data, options, rgba => HdrpMaskMap.ToOrm(rgba, material));
    }

    private AssetId CookTexture(string key, string file, TextureKind kind, ModelCookOptions options,
        Action<u8[]> transform)
    {
        var id = AssetId.FromKey(key);
        if (session.Contains(id)) return id;

        var (rgba, width, height) = TextureCooker.Decode(file);
        transform(rgba);
        if (kind == TextureKind.Color && TextureCooker.HasCutout(rgba)) _cutoutTextures.Add(id);
        if (session.Keeps(id)) return id;
        var texture = TextureCooker.Cook(rgba, width, height, kind, options.Textures);
        session.Add(new AssetEntry(id, AssetType.Texture, files.Relative(file), texture.Write(session), []));
        logger.LogInformation("Texture {File} ({Kind}, {Width}x{Height}): {Bytes} bytes", files.Relative(file), kind,
            width, height, texture.Bytes);
        return id;
    }
}
