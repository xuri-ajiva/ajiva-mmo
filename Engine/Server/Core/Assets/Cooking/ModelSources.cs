using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Server.Core.Assets.Cooking.Shapes;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>
/// Cooks the models that prefabs refer to by source file, each once per session. A model's assets are keyed
/// <c>&lt;root name&gt;/&lt;path below the root without extension&gt;</c> in lower case, so <c>Props/cube.obj</c> gives
/// the same ids as <c>cook cube.obj --key props/cube</c>. Textures are keyed under the root name, so models cooked
/// together share the images they have in common.
/// </summary>
/// <param name="options">The options every model is cooked with; the key prefixes are replaced per model.</param>
public sealed class ModelSources(
    CookSession session, SourceFiles files, UnityMaterialLibrary? unity, ModelCookOptions options, ILogger logger)
{
    /// <summary>How far <see cref="FindSource"/> looks in each model; San Miguel has 2,400.</summary>
    private const i32 MostMeshes = 10_000;

    private readonly ModelCooker _cooker = new(session, files, unity, logger);
    private readonly Dictionary<string, CookedModel> _cooked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<AssetId, (Vector3 Min, Vector3 Max)> _meshBounds = [];
    private readonly string _prefix = Path.GetFileName(files.Root).ToLowerInvariant();

    /// <summary>Cooks the material files that prefabs and levels refer to, into the same session.</summary>
    private MaterialCooker Materials => field ??= new MaterialCooker(session, files, this);

    private static readonly HashSet<string> ModelExtensions =
        new([".obj", ".fbx", ".gltf", ".glb", ".dae", ".blend", ".3ds"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="path"/> names a model file this cooker can import.</summary>
    public static bool IsModel(string path) => ModelExtensions.Contains(Path.GetExtension(path)) || ShapeModels.IsShape(path);

    /// <summary>Cooks <paramref name="modelPath"/> once per session and returns its cooked parts and scene.</summary>
    public CookedModel CookModel(string modelPath)
    {
        var full = Path.GetFullPath(modelPath);
        if (!File.Exists(full)) throw new InvalidDataException($"Model {modelPath} does not exist.");
        var relative = files.Relative(full);
        if (relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new InvalidDataException($"Model {full} is outside the source folder {files.Root}.");

        if (!_cooked.TryGetValue(full, out var model))
        {
            var key = KeyOf(_prefix, relative);
            _cooked[full] = model = _cooker.Cook(full, options with { KeyPrefix = key, TextureKeyPrefix = _prefix }, CookMaterial);
            foreach (var bounds in model.Scene.Meshes) _meshBounds[bounds.Mesh] = (bounds.Min, bounds.Max);
        }

        return model;
    }

    private static string KeyOf(string prefix, string relative) => $"{prefix}/{Path.ChangeExtension(relative, null).ToLowerInvariant()}";

    /// <summary>
    /// The reference below <paramref name="root"/>, such as <c>Props/shapes.obj#mesh/1/Orb</c>, that a mesh or a material was
    /// cooked from with this folder as the source. Null if no file there gives this id.
    /// </summary>
    /// <param name="name">What the catalog calls the asset.</param>
    public static string? FindSource(string root, AssetId id, AssetType type, string name)
    {
        var files = new SourceFiles(root);
        var prefix = Path.GetFileName(files.Root).ToLowerInvariant();
        List<(string File, string Key)> models = [];
        foreach (var path in Directory.EnumerateFiles(files.Root, "*", SearchOption.AllDirectories))
        {
            var relative = files.Relative(path);
            if (IsModel(path)) models.Add((relative, KeyOf(prefix, relative)));
            else if (type == AssetType.Material && path.EndsWith(MaterialCooker.Suffix, StringComparison.OrdinalIgnoreCase) &&
                     MaterialCooker.IdOf(prefix, relative) == id) return relative;
        }

        switch (type)
        {
            case AssetType.Material:
                return models.Where(model => ModelCooker.MaterialId(model.Key, name) == id)
                    .Select(model => $"{model.File}#material/{name}").FirstOrDefault();
            case AssetType.Mesh:
                for (var index = 0; index < MostMeshes; index++)
                    foreach (var (file, key) in models)
                        if (ModelCooker.MeshId(key, index, name) == id) return $"{file}#mesh/{index}/{name}";
                return null;
            default:
                return null;
        }
    }

    /// <summary>Cooks a material file (<see cref="MaterialCooker"/>), found like a model in <see cref="ResolveRelative"/>.</summary>
    public AssetId CookMaterial(string reference, string? relativeTo) => Materials.Cook(Find(reference, relativeTo));

    /// <exception cref="InvalidDataException">There is no such file in the source folder.</exception>
    internal AssetId CookTexture(string path, string relativeTo, TextureKind kind) =>
        _cooker.CookTextureFile(path, relativeTo, kind, options with { TextureKeyPrefix = _prefix });

    /// <summary>Model-space bounds of a mesh cooked in this session, if known.</summary>
    public bool TryGetMeshBounds(AssetId meshId, out (Vector3 Min, Vector3 Max) bounds) =>
        _meshBounds.TryGetValue(meshId, out bounds);

    /// <summary>
    /// Resolves <paramref name="modelReference"/> relative to <paramref name="relativeTo"/>, falling back to
    /// <see cref="SourceFiles.Resolve"/> (root-relative and unique filename lookup) before resolving <paramref name="part"/>.
    /// </summary>
    public AssetId ResolveRelative(string modelReference, string? relativeTo, string part) =>
        Resolve(Find(modelReference, relativeTo), part);

    internal string Find(string reference, string? relativeTo)
    {
        var direct = relativeTo is not null ? Path.Combine(relativeTo, reference) : reference;
        return File.Exists(direct) ? direct : files.Resolve(reference, relativeTo) ?? direct;
    }

    /// <summary>
    /// The asset <paramref name="part"/> names in the model at <paramref name="modelPath"/>: <c>level</c>,
    /// <c>material/&lt;name&gt;</c>, <c>mesh/&lt;name&gt;</c>, or <c>mesh/&lt;index&gt;/&lt;name&gt;</c> when several
    /// meshes share the name. Cooks the model first unless this session already did.
    /// </summary>
    /// <exception cref="InvalidDataException">The model is missing, outside the root, or has no such part.</exception>
    public AssetId Resolve(string modelPath, string part)
    {
        var model = CookModel(modelPath);
        var relative = files.Relative(Path.GetFullPath(modelPath));

        var segments = part.Split('/');
        var found = segments switch
        {
            ["level"] => model.Level,
            ["material", var name] => model.Materials.GetValueOrDefault(name),
            ["mesh", var name] => model.Meshes.Count(mesh => mesh.Name == name) > 1
                ? throw new InvalidDataException(
                    $"{relative} has several meshes called {name}; use mesh/<index>/{name} with one of " +
                    string.Join(", ", model.Meshes.Index().Where(mesh => mesh.Item.Name == name).Select(mesh => mesh.Index)) + ".")
                : model.Meshes.FirstOrDefault(mesh => mesh.Name == name).Id,
            ["mesh", var index, var name] when i32.TryParse(index, out var i) && i >= 0 && i < model.Meshes.Count &&
                                               model.Meshes[i].Name == name => model.Meshes[i].Id,
            ["animation", var name] => model.AnimationClips.Count(clip => clip.Name == name) > 1
                ? throw new InvalidDataException(
                    $"{relative} has several animations called {name}; use animation/<index>/{name} with one of " +
                    string.Join(", ", model.AnimationClips.Index().Where(clip => clip.Item.Name == name).Select(clip => clip.Index)) + ".")
                : model.AnimationClips.FirstOrDefault(clip => clip.Name == name).Id,
            ["animation", var index, var name] when i32.TryParse(index, out var i) && i >= 0 && i < model.AnimationClips.Count &&
                                                    model.AnimationClips[i].Name == name => model.AnimationClips[i].Id,
            _ => default,
        };
        if (found.IsEmpty)
            throw new InvalidDataException(
                $"{relative} has no {part}. Meshes: {string.Join(", ", model.Meshes.Select(mesh => mesh.Name).Distinct())}; " +
                $"materials: {string.Join(", ", model.Materials.Keys)}; " +
                $"animations: {string.Join(", ", model.AnimationClips.Select(clip => clip.Name).Distinct())}.");
        return found;
    }
}
