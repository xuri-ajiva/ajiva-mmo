using Client.Wgsl;
using Common.Assets;
using Server.Common.Assets.Cooking;

namespace Client.Editor.Assets;

/// <summary>What to cook from source files, and how.</summary>
/// <param name="Path">A model, a prefab, or a folder: every prefab under it.</param>
/// <param name="Source">Where models and textures are keyed from; null for the folder, or the file's folder.</param>
/// <param name="Key">The key of a single model or prefab; null for its file name. Not for folders.</param>
internal sealed record SourceCookInput(string Path, string? Source = null, string? Key = null, f32 Scale = 1,
    i32 Bc7UberLevel = 1, bool Strict = false, i32 MaxTextureResolution = 4096);

/// <summary>
/// Cooks a model, a prefab (<see cref="PrefabCooker"/>) or every prefab under a folder. Prefabs bring the model files
/// they name into the same session (<see cref="ModelSources"/>). It lives in the editor because the editor knows the
/// shaders' vertex layouts.
/// </summary>
internal static class SourceCook
{
    private const string PrefabSuffix = ".prefab.json";

    public static bool IsPrefabFile(string path) => path.EndsWith(PrefabSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The folder everything <see cref="Cook"/> reads is in.</summary>
    public static string SourceFolder(SourceCookInput input) => Path.GetFullPath(
        input.Source ?? (Directory.Exists(input.Path) ? input.Path : Path.GetDirectoryName(Path.GetFullPath(input.Path))!));

    /// <param name="known">The published assets prefabs may refer to by key, and their types.</param>
    /// <returns>What was cooked, for logs.</returns>
    /// <exception cref="InvalidDataException">A source is missing or malformed. The session is incomplete then.</exception>
    public static string Cook(CookSession session, SourceCookInput input, IReadOnlyDictionary<AssetId, AssetType> known,
        ILogger logger)
    {
        var folder = Directory.Exists(input.Path);
        if (!folder && !File.Exists(input.Path)) throw new InvalidDataException($"{input.Path} does not exist.");
        var source = SourceFolder(input);
        if (!Directory.Exists(source)) throw new InvalidDataException($"The source folder {source} does not exist.");

        var files = new SourceFiles(source);
        var unity = new UnityMaterialLibrary(source);
        logger.LogInformation("Source {Source}: {Materials} Unity materials", source, unity.Count);
        var materials = unity.Count > 0 ? unity : null;
        if (!folder && !IsPrefabFile(input.Path))
        {
            var key = input.Key ?? Path.GetFileNameWithoutExtension(input.Path).ToLowerInvariant();
            var level = new ModelCooker(session, files, materials, logger).Cook(input.Path, ModelOptions(input, key)).Level;
            return $"{level} ({key})";
        }

        var prefabs = folder
            ? Directory.EnumerateFiles(input.Path, "*" + PrefabSuffix, SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal).Select(path => (Path: path, Key: PrefabKey(path))).ToList()
            : [(input.Path, input.Key ?? PrefabKey(input.Path))];
        if (prefabs.Count == 0) throw new InvalidDataException($"No *{PrefabSuffix} files under {input.Path}.");
        if (prefabs.GroupBy(prefab => prefab.Key).FirstOrDefault(group => group.Count() > 1) is { } duplicate)
            throw new InvalidDataException($"Several prefabs would get the key {duplicate.Key}: " +
                                           $"{string.Join(", ", duplicate.Select(prefab => prefab.Path))}");

        var models = new ModelSources(session, files, materials, ModelOptions(input, ""), logger);
        var cooker = new PrefabCooker(session, known, models);
        foreach (var (path, key) in prefabs)
        {
            try
            {
                logger.LogInformation("Prefab {Key}: {Id}", key, cooker.Cook(path, key));
            }
            catch (InvalidDataException e)
            {
                throw new InvalidDataException($"{path}: {e.Message}", e);
            }
        }

        return prefabs.Count == 1 ? prefabs[0].Key : $"{prefabs.Count} prefabs";
    }

    private static ModelCookOptions ModelOptions(SourceCookInput input, string key) => new(key,
        PbrGBufferShader.AttributesLayout, input.Scale,
        new TextureCookOptions(input.Bc7UberLevel, MaxResolution: input.MaxTextureResolution),
        TreatWarningsAsErrors: input.Strict);

    private static string PrefabKey(string path) => Path.GetFileName(path)[..^PrefabSuffix.Length].ToLowerInvariant();
}
