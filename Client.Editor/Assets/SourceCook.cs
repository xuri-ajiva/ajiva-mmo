using Client.Renderer.Resources;
using Common.Assets;
using Server.Common.Assets.Cooking;

namespace Client.Editor.Assets;

/// <summary>What to cook from source files, and how.</summary>
/// <param name="Path">A model, a material (<c>*.material.json</c>), a prefab, a level (<c>*.level.json</c>), or a folder of prefabs/levels.</param>
/// <param name="Source">Where models and textures are keyed from; null for the project a level, prefab or material is in, or the folder.</param>
/// <param name="Key">The key of a single model, prefab, or level; null for its file name. Not for folders.</param>
internal sealed record SourceCookInput(string Path, string? Source = null, string? Key = null, f32 Scale = 1,
    i32 Bc7UberLevel = 1, bool Strict = false, i32 MaxTextureResolution = 4096, bool AllowNewTags = false);

/// <summary>
/// Cooks a model, a prefab (<see cref="PrefabCooker"/>), a level (<see cref="LevelCooker"/>), or every prefab/level
/// under a folder. Referenced models and prefabs are cooked into the same session. Lives in the editor because the
/// editor knows the shaders' vertex layouts.
/// </summary>
internal static class SourceCook
{
    private const string PrefabSuffix = ".prefab.json";
    private const string LevelSuffix = LevelCooker.LevelSuffix;

    private static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(30);

    public static bool IsPrefabFile(string path) => path.EndsWith(PrefabSuffix, StringComparison.OrdinalIgnoreCase);
    public static bool IsLevelFile(string path) => path.EndsWith(LevelSuffix, StringComparison.OrdinalIgnoreCase);

    public static bool IsMaterialFile(string path) => MaterialCooker.IsMaterial(path);

    /// <summary>The folder everything <see cref="Cook"/> reads is in.</summary>
    public static string SourceFolder(SourceCookInput input)
    {
        if (input.Source is not null) return Path.GetFullPath(input.Source);
        var start = Directory.Exists(input.Path)
            ? Path.GetFullPath(input.Path)
            : Path.GetDirectoryName(Path.GetFullPath(input.Path))!;
        // Levels, prefabs and materials refer to files in the folders next to theirs.
        if (IsLevelFile(input.Path) || IsPrefabFile(input.Path) || IsMaterialFile(input.Path) || Directory.Exists(input.Path))
        {
            if (AssetProject.FindUpwards(start) is { } project) return project.RootDirectory;
            if (FindTagRoot(start) is { } tagRoot) return tagRoot;
        }

        return start;
    }

    private static TagRegistry? ResolveTags(string startDirectory, string sourceRoot, ILogger logger)
    {
        if (AssetProject.FindUpwards(startDirectory, sourceRoot) is { } project)
        {
            logger.LogInformation("Project {Project} ({Root}): {Tags} tags", project.Name, project.RootDirectory, project.Tags.Tags.Count);
            return project.Tags;
        }

        return TagRegistry.FindUpwards(startDirectory, sourceRoot);
    }

    private static string? FindTagRoot(string startDirectory)
    {
        var current = Path.GetFullPath(startDirectory);
        for (var depth = 0; depth < 6 && current is not null; depth++)
        {
            if (File.Exists(Path.Combine(current, TagRegistry.FileName))) return current;
            current = Path.GetDirectoryName(current);
        }

        return null;
    }

    /// <param name="known">The published assets prefabs and levels may refer to by key, and their types.</param>
    /// <param name="published">Reads one of the published prefabs, for prefabs that contain it.</param>
    /// <returns>What was cooked, for logs.</returns>
    /// <exception cref="InvalidDataException">A source is missing or malformed. The session is incomplete then.</exception>
    public static string Cook(CookSession session, SourceCookInput input, IReadOnlyDictionary<AssetId, AssetType> known,
        Func<AssetId, (AssetEntry Entry, PrefabData Prefab)> published, ILogger logger)
    {
        var folder = Directory.Exists(input.Path);
        if (!folder && !File.Exists(input.Path)) throw new InvalidDataException($"{input.Path} does not exist.");
        var source = SourceFolder(input);
        if (!Directory.Exists(source)) throw new InvalidDataException($"The source folder {source} does not exist.");

        var files = new SourceFiles(source);
        var unity = new UnityMaterialLibrary(source);
        logger.LogInformation("Source {Source}: {Materials} Unity materials", source, unity.Count);
        var materials = unity.Count > 0 ? unity : null;

        if (!folder && !IsPrefabFile(input.Path) && !IsLevelFile(input.Path) && !IsMaterialFile(input.Path))
        {
            var key = input.Key ?? Path.GetFileNameWithoutExtension(input.Path).ToLowerInvariant();
            var level = new ModelCooker(session, files, materials, logger).Cook(input.Path, ModelOptions(input, key)).Level;
            return $"{level} ({key})";
        }

        var models = new ModelSources(session, files, materials, ModelOptions(input, ""), logger);

        if (!folder && IsMaterialFile(input.Path)) return $"{models.CookMaterial(input.Path, null)} ({Path.GetFileName(input.Path)})";

        var prefabCooker = new PrefabCooker(session, known, models, published);

        if (!folder && IsLevelFile(input.Path))
        {
            var key = input.Key ?? LevelKey(input.Path);
            var tagRegistry = ResolveTags(Path.GetDirectoryName(Path.GetFullPath(input.Path))!, source, logger);
            var cooker = new LevelCooker(session, known, models, tagRegistry, input.AllowNewTags, logger, prefabCooker);
            var id = cooker.Cook(input.Path, key);
            logger.LogInformation("Level {Key}: {Id}", key, id);
            CookCopies(session, input.Path, source, known, prefabCooker, cooker, logger);
            return $"{id} ({key})";
        }

        var prefabs = folder
            ? Directory.EnumerateFiles(input.Path, "*" + PrefabSuffix, SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal).Select(path => (Path: path, Key: PrefabKey(path))).ToList()
            : [(input.Path, input.Key ?? PrefabKey(input.Path))];
        var levels = folder
            ? Directory.EnumerateFiles(input.Path, "*" + LevelSuffix, SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal).Select(path => (Path: path, Key: LevelKey(path))).ToList()
            : [];

        if (prefabs.Count == 0 && levels.Count == 0)
            throw new InvalidDataException($"No *{PrefabSuffix} or *{LevelSuffix} files under {input.Path}.");
        if (prefabs.GroupBy(prefab => prefab.Key).FirstOrDefault(group => group.Count() > 1) is { } duplicatePrefab)
            throw new InvalidDataException($"Several prefabs would get the key {duplicatePrefab.Key}: " +
                                           $"{string.Join(", ", duplicatePrefab.Select(prefab => prefab.Path))}");
        if (levels.GroupBy(level => level.Key).FirstOrDefault(group => group.Count() > 1) is { } duplicateLevel)
            throw new InvalidDataException($"Several levels would get the key {duplicateLevel.Key}: " +
                                           $"{string.Join(", ", duplicateLevel.Select(level => level.Path))}");

        foreach (var (path, key) in prefabs)
        {
            try
            {
                logger.LogInformation("Prefab {Key}: {Id}", key, prefabCooker.Cook(path, key));
            }
            catch (InvalidDataException e)
            {
                throw new InvalidDataException($"{path}: {e.Message}", e);
            }
        }

        if (levels.Count > 0)
        {
            var tagRegistry = ResolveTags(Path.GetFullPath(input.Path), source, logger);
            var levelCooker = new LevelCooker(session, known, models, tagRegistry, input.AllowNewTags, logger, prefabCooker);
            foreach (var (path, key) in levels)
            {
                try
                {
                    logger.LogInformation("Level {Key}: {Id}", key, levelCooker.Cook(path, key));
                }
                catch (InvalidDataException e)
                {
                    throw new InvalidDataException($"{path}: {e.Message}", e);
                }
            }
        }

        if (!folder)
        {
            var tagRegistry = ResolveTags(Path.GetDirectoryName(Path.GetFullPath(input.Path))!, source, logger);
            CookCopies(session, input.Path, source, known, prefabCooker,
                new LevelCooker(session, known, models, tagRegistry, input.AllowNewTags, logger, prefabCooker), logger);
        }

        return (prefabs.Count, levels.Count) switch
        {
            (1, 0) => prefabs[0].Key,
            (0, 1) => levels[0].Key,
            (> 0, 0) => $"{prefabs.Count} prefabs",
            (0, > 0) => $"{levels.Count} levels",
            _ => $"{prefabs.Count} prefabs, {levels.Count} levels",
        };
    }

    /// <summary>
    /// Cooks the published levels and prefabs again that have a copy of <paramref name="changed"/> in them, also through
    /// others, and nothing else of what they refer to. One that doesn't cook keeps its old copy.
    /// </summary>
    private static void CookCopies(CookSession session, string changed, string source, IReadOnlyDictionary<AssetId, AssetType> known,
        PrefabCooker prefabs, LevelCooker levels, ILogger logger)
    {
        List<(string Path, AssetId Id, IReadOnlyList<string> Copied)> files = [];
        foreach (var path in Directory.EnumerateFiles(source, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            if (!IsLevelFile(path) && !IsPrefabFile(path)) continue;
            var id = IsLevelFile(path) ? LevelCooker.IdOf(LevelKey(path)) : PrefabCooker.IdOf(PrefabKey(path));
            if (!known.ContainsKey(id)) continue;
            try
            {
                var full = Path.GetFullPath(path);
                files.Add((full, id, IsLevelFile(path) ? LevelCooker.FilesCopiedInto(full) : prefabs.FilesCopiedInto(full)));
            }
            catch (InvalidDataException e)
            {
                logger.LogWarning("{Path} can't be read, so it isn't cooked again if it contains {Changed}: {Reason}", path, changed, e.Message);
            }
        }

        HashSet<string> outdated = new([Path.GetFullPath(changed)], StringComparer.OrdinalIgnoreCase);
        while (files.Where(file => !outdated.Contains(file.Path) && file.Copied.Any(outdated.Contains)).ToList() is { Count: > 0 } more)
            outdated.UnionWith(more.Select(file => file.Path));
        outdated.Remove(Path.GetFullPath(changed));
        if (outdated.Count == 0) return;

        var copies = files.Where(file => outdated.Contains(file.Path)).ToList();
        session.Keep(known.Keys.Except(copies.Select(copy => copy.Id)).ToHashSet());
        foreach (var (path, _, _) in copies)
        {
            try
            {
                if (IsLevelFile(path)) levels.Cook(path, LevelKey(path));
                else prefabs.Cook(path, PrefabKey(path));
                logger.LogInformation("{Path} contains {Changed} and is cooked again too", path, changed);
            }
            catch (InvalidDataException e)
            {
                logger.LogError("{Path} contains {Changed}, but keeps what it was before: {Reason}", path, changed, e.Message);
            }
        }
    }

    /// <summary>
    /// Reads prefabs for <see cref="Cook"/>, which is not async: it runs on a thread of its own, which waits here.
    /// </summary>
    public static Func<AssetId, (AssetEntry Entry, PrefabData Prefab)> PublishedFrom(IAssetSource assets, CancellationToken token) => id =>
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(LoadTimeout);
        try
        {
            var (entry, _, prefab) = PrefabAssets.LoadAsync(assets, id, 0, timeout.Token).GetAwaiter().GetResult();
            return (entry, prefab);
        }
        catch (AssetLoadException e)
        {
            throw new InvalidDataException(e.Message, e);
        }
        catch (OperationCanceledException e) when (!token.IsCancellationRequested)
        {
            throw new InvalidDataException($"The published prefab {id} did not arrive within {LoadTimeout.TotalSeconds:F0} s.", e);
        }
    };

    private static ModelCookOptions ModelOptions(SourceCookInput input, string key) => new(key,
        SceneVertex.Layout, input.Scale,
        new TextureCookOptions(input.Bc7UberLevel, MaxResolution: input.MaxTextureResolution),
        TreatWarningsAsErrors: input.Strict);

    private static string PrefabKey(string path) => Path.GetFileName(path)[..^PrefabSuffix.Length].ToLowerInvariant();
    private static string LevelKey(string path) => Path.GetFileName(path)[..^LevelSuffix.Length].ToLowerInvariant();
}
