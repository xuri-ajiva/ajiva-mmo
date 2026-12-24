using System.Collections.Concurrent;
using System.Globalization;
using Client.Editor.Workspace;
using Common.Assets;
using Server.Common.Assets.Cooking;
using Server.Common.Assets.Cooking.Shapes;

namespace Client.Editor.Assets;

/// <summary>
/// Resolves editor asset reference strings (<c>32-hex AssetId</c>, <c>@alias#mesh/Name</c>,
/// <c>relative.obj#material/Name</c>, or direct catalog keys) to their cooked <see cref="AssetId"/> or source file
/// path for live Shadow World previews.
/// </summary>
public static class AssetPreviewResolver
{
    /// <summary>How many meshes of a model are searched for one that is named without its place among them.</summary>
    private const i32 MeshesSearched = 1024;

    /// <summary>What <see cref="ShapeModels.MaterialFiles"/> gave for a shape, by its path, and when that was written.</summary>
    private static readonly ConcurrentDictionary<string, (DateTime Written, IReadOnlyDictionary<string, string> Files)> ShapeMaterials = [];

    /// <summary>Parses a 32-hex <see cref="AssetId"/> string (such as one dragged from the Catalog).</summary>
    public static bool TryParseDirectId(string? reference, out AssetId id)
    {
        id = default;
        if (string.IsNullOrWhiteSpace(reference)) return false;
        var trimmed = reference.Trim();
        if (trimmed.Length == 32 &&
            u128.TryParse(trimmed, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var raw))
        {
            id = new AssetId(raw);
            return true;
        }

        return false;
    }

    public static AssetId Resolve(string? reference, string? documentFilePath = null,
        IReadOnlyDictionary<string, string>? levelAliases = null, Func<AssetId, bool>? catalogContains = null)
    {
        if (string.IsNullOrWhiteSpace(reference)) return default;

        // 1. Direct 32-hex AssetId (e.g. dragged from Asset Browser -> Catalog).
        if (TryParseDirectId(reference, out var direct))
            return direct;

        // Preserve trailing spaces inside #mesh/<name> or #material/<name> (some OBJ groups end in whitespace).
        var leadingTrimmed = reference.TrimStart();

        // 2. Expand @alias prefix using LevelDocument.Assets if present.
        var expanded = ExpandAlias(leadingTrimmed, levelAliases);

        // 3. Model-part reference: <relativeModelPath>#mesh/<Name>, #mesh/<idx>/<Name>, the same with animation, or #material/<Name>
        var split = expanded.IndexOf('#');
        if (split > 0)
        {
            var filePart = expanded[..split].Trim();
            var subPart = expanded[(split + 1)..];
            var prefixes = CandidateModelPrefixes(filePart, documentFilePath);
            if (prefixes.Count > 0)
            {
                var kind = subPart.StartsWith("mesh/", StringComparison.OrdinalIgnoreCase) ? "mesh"
                    : subPart.StartsWith("animation/", StringComparison.OrdinalIgnoreCase) ? "animation" : null;
                if (kind is not null)
                {
                    var rest = subPart[(kind.Length + 1)..];
                    var slash = rest.IndexOf('/');
                    var hasExplicitIndex = slash > 0 &&
                        i32.TryParse(rest[..slash], NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

                    if (catalogContains is not null)
                    {
                        foreach (var prefix in prefixes)
                        {
                            if (hasExplicitIndex)
                            {
                                var candidate = AssetId.FromKey($"{prefix}/{kind}/{rest}");
                                if (catalogContains(candidate)) return candidate;
                            }
                            else
                            {
                                for (var idx = 0; idx < MeshesSearched; idx++)
                                {
                                    var candidate = AssetId.FromKey($"{prefix}/{kind}/{idx}/{rest}");
                                    if (catalogContains(candidate)) return candidate;
                                }
                            }
                        }
                    }

                    // Fallback when catalog is unavailable or asset is not yet cooked.
                    var primary = prefixes[0];
                    return hasExplicitIndex
                        ? AssetId.FromKey($"{primary}/{kind}/{rest}")
                        : AssetId.FromKey($"{primary}/{kind}/0/{rest}");
                }

                if (subPart.StartsWith("material/", StringComparison.OrdinalIgnoreCase))
                {
                    var matName = subPart["material/".Length..];
                    if (ShapeModels.IsShape(filePart) && ShapeMaterialFile(FindSourceFile(filePart, documentFilePath), matName) is { } named)
                        return MaterialId(named);
                    if (catalogContains is not null)
                    {
                        foreach (var prefix in prefixes)
                        {
                            var candidate = AssetId.FromKey($"{prefix}/material/{matName}");
                            if (catalogContains(candidate)) return candidate;
                        }
                    }

                    return AssetId.FromKey($"{prefixes[0]}/material/{matName}");
                }
            }
        }

        // 4. Material file.
        if (MaterialFile(expanded, documentFilePath) is { } material) return MaterialId(material);

        // 5. Direct catalog key.
        return AssetId.FromKey(expanded.Trim());
    }

    /// <summary>The material file that a shape's material is, or null if it is one of the shape's own.</summary>
    private static string? ShapeMaterialFile(string shapePath, string material)
    {
        var written = File.GetLastWriteTimeUtc(shapePath);
        if (!ShapeMaterials.TryGetValue(shapePath, out var known) || known.Written != written)
        {
            IReadOnlyDictionary<string, string> files;
            try
            {
                files = ShapeModels.MaterialFiles(shapePath);
            }
            catch (Exception e) when (e is InvalidDataException or IOException)
            {
                // Cooking it says what is wrong with it.
                files = new Dictionary<string, string>();
            }

            ShapeMaterials[shapePath] = known = (written, files);
        }

        return known.Files.TryGetValue(material, out var file) ? FindSourceFile(file, shapePath) : null;
    }

    /// <summary>The full path of the material file a reference names, or null if it names something else.</summary>
    public static string? MaterialFile(string? reference, string? documentFilePath,
        IReadOnlyDictionary<string, string>? levelAliases = null)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        var file = ExpandAlias(reference.Trim(), levelAliases);
        return MaterialCooker.IsMaterial(file) ? FindSourceFile(file, documentFilePath) : null;
    }

    /// <summary>The name of a file without what says its kind; prefabs and levels are cooked with it as key unless another is given.</summary>
    public static string DefaultKey(string file)
    {
        var name = Path.GetFileName(file);
        foreach (var suffix in (ReadOnlySpan<string>)[".prefab.json", ".level.json", MaterialCooker.Suffix, SoundCooker.SettingsSuffix])
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return name[..^suffix.Length].ToLowerInvariant();
        return Path.GetFileNameWithoutExtension(name).ToLowerInvariant();
    }

    /// <summary>What <see cref="MaterialCooker"/> calls the material of a file.</summary>
    public static AssetId MaterialId(string fullPath) =>
        AssetId.FromKey($"{ProjectKey(fullPath)[..^MaterialCooker.Suffix.Length].ToLowerInvariant()}/material");

    /// <summary>The full path of the file that a reference names, or of the model whose part it names.</summary>
    /// <returns>Where it should be if there is no such file.</returns>
    public static string SourceFile(string reference, string? documentFilePath, IReadOnlyDictionary<string, string>? levelAliases = null)
    {
        var expanded = ExpandAlias(reference.Trim(), levelAliases);
        var part = expanded.IndexOf('#');
        return FindSourceFile(part > 0 ? expanded[..part] : expanded, documentFilePath);
    }

    /// <summary>
    /// The project's source of a cooked material: the full path of its file, or of its model followed by
    /// <c>#material/Name</c>. Null if the project has none.
    /// </summary>
    /// <param name="name">What the catalog calls the material.</param>
    public static string? MaterialSource(AssetId id, string name)
    {
        var root = EditorPaths.FindResourcesRoot();
        if (!Directory.Exists(root)) return null;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (MaterialCooker.IsMaterial(file) && MaterialId(file) == id) return file;
            if (ModelSources.IsModel(file) &&
                CandidateModelPrefixes(file, null).Any(prefix => AssetId.FromKey($"{prefix}/material/{name}") == id))
                return $"{file}#material/{name}";
        }

        return null;
    }

    /// <summary>What <see cref="MaterialCooker"/> calls a texture that a material file names.</summary>
    public static AssetId TextureId(string file, string materialPath, TextureKind kind)
    {
        var full = SourceFile(file, materialPath);
        var root = SourceCook.SourceFolder(new SourceCookInput(materialPath));
        return AssetId.FromKey($"{Path.GetFileName(root).ToLowerInvariant()}/texture/{Path.GetRelativePath(root, full).Replace('\\', '/')}#{kind}");
    }

    /// <summary>A file's path from its project's folder, that folder included.</summary>
    private static string ProjectKey(string fullPath)
    {
        var root = SourceCook.SourceFolder(new SourceCookInput(fullPath));
        return $"{Path.GetFileName(root)}/{Path.GetRelativePath(root, fullPath).Replace('\\', '/')}";
    }

    /// <summary>Resolves an <c>@alias</c> or relative file reference to a full path on disk, or null if not a file path.</summary>
    public static string? ResolveFilePath(string? reference, string? documentFilePath,
        IReadOnlyDictionary<string, string>? levelAliases = null)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        var expanded = ExpandAlias(reference.Trim(), levelAliases);
        var split = expanded.IndexOf('#');
        var filePart = split > 0 ? expanded[..split] : expanded;
        if (string.IsNullOrWhiteSpace(filePart)) return null;

        if (Path.IsPathRooted(filePart))
            return Path.GetFullPath(filePart);

        var baseDir = documentFilePath is not null && Path.GetDirectoryName(documentFilePath) is { } docDir
            ? docDir
            : EditorPaths.FindResourcesRoot();
        return Path.GetFullPath(Path.Combine(baseDir, filePart));
    }

    /// <summary>
    /// Returns the cooked <c>ModelCooker</c> key prefix (e.g. <c>resources/temple/templemodel</c> or
    /// <c>temple/templemodel</c>) for a model reference, preferring whichever prefix exists in the catalog.
    /// </summary>
    public static string? ResolveModelKeyPrefix(string? reference, string? documentFilePath,
        IReadOnlyDictionary<string, string>? levelAliases = null, Func<AssetId, bool>? catalogContains = null)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        var expanded = ExpandAlias(reference.Trim(), levelAliases);
        var split = expanded.IndexOf('#');
        var filePart = split > 0 ? expanded[..split] : expanded;
        var prefixes = CandidateModelPrefixes(filePart, documentFilePath);
        if (prefixes.Count == 0) return null;

        if (catalogContains is not null)
        {
            foreach (var prefix in prefixes)
            {
                if (catalogContains(AssetId.FromKey($"{prefix}/level")))
                    return prefix;
            }
        }

        return prefixes[0];
    }

    /// <summary>
    /// Returns candidate <c>ModelCooker</c> key prefixes:
    /// <c>&lt;rel&gt;</c> (from subfolder prefab cook), <c>resources/&lt;rel&gt;</c> (from
    /// <see cref="Server.Common.Assets.Cooking.ModelSources"/> rooted at <c>Client/resources</c>), and bare file name
    /// (direct single-model cook).
    /// </summary>
    public static IReadOnlyList<string> CandidateModelPrefixes(string filePart, string? documentFilePath)
    {
        var resourcesRoot = EditorPaths.FindResourcesRoot();
        var fullModelPath = FindSourceFile(filePart, documentFilePath);
        var rel = Path.GetRelativePath(resourcesRoot, fullModelPath).Replace('\\', '/');
        if (rel.StartsWith("..", StringComparison.Ordinal)) return [];
        var dot = rel.LastIndexOf('.');
        if (dot > 0) rel = rel[..dot];
        var lowerRel = rel.ToLowerInvariant();
        var rootName = Path.GetFileName(resourcesRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .ToLowerInvariant();
        var fileNameOnly = Path.GetFileNameWithoutExtension(fullModelPath).ToLowerInvariant();

        List<string> result = [lowerRel];
        if (!string.IsNullOrEmpty(rootName))
            result.Add($"{rootName}/{lowerRel}");
        if (!string.IsNullOrEmpty(fileNameOnly) && !result.Contains(fileNameOnly, StringComparer.Ordinal))
            result.Add(fileNameOnly);
        return result;
    }

    /// <summary>
    /// The file a document names: next to the document, from the resources folder, or the only one of that name there.
    /// If there is none, where it would be next to the document.
    /// </summary>
    private static string FindSourceFile(string filePart, string? documentFilePath)
    {
        var resourcesRoot = EditorPaths.FindResourcesRoot();
        string fullModelPath;
        if (Path.IsPathRooted(filePart))
            fullModelPath = Path.GetFullPath(filePart);
        else if (documentFilePath is not null && Path.GetDirectoryName(documentFilePath) is { } docDir)
        {
            var fromDoc = Path.GetFullPath(Path.Combine(docDir, filePart));
            var fromRoot = Path.GetFullPath(Path.Combine(resourcesRoot, filePart));
            var docRel = Path.GetRelativePath(resourcesRoot, docDir).Replace('\\', '/');
            var duplicatedSubdir = !string.IsNullOrEmpty(docRel) && docRel != "." &&
                filePart.Replace('\\', '/').StartsWith(docRel + "/", StringComparison.OrdinalIgnoreCase);
            fullModelPath = !File.Exists(fromDoc) && (File.Exists(fromRoot) || duplicatedSubdir) ? fromRoot : fromDoc;
        }
        else
            fullModelPath = Path.GetFullPath(Path.Combine(resourcesRoot, filePart));

        // If the file isn't at the literal relative path (e.g. unsaved prefab referring to "dragon.obj"),
        // check Props/ and Levels/ first, then fall back to a unique filename match under Client/resources.
        if (!File.Exists(fullModelPath) && Directory.Exists(resourcesRoot))
        {
            var inProps = Path.GetFullPath(Path.Combine(resourcesRoot, "Props", filePart));
            var inLevels = Path.GetFullPath(Path.Combine(resourcesRoot, "Levels", filePart));
            if (File.Exists(inProps))
                fullModelPath = inProps;
            else if (File.Exists(inLevels))
                fullModelPath = inLevels;
            else
            {
                var fileName = Path.GetFileName(filePart);
                if (!string.IsNullOrEmpty(fileName))
                {
                    var matches = Directory.EnumerateFiles(resourcesRoot, fileName, SearchOption.AllDirectories)
                        .Take(2).ToArray();
                    if (matches.Length == 1)
                        fullModelPath = Path.GetFullPath(matches[0]);
                }
            }
        }

        return fullModelPath;
    }

    internal static string ExpandAlias(string text, IReadOnlyDictionary<string, string>? levelAliases)
    {
        if (!text.StartsWith('@') || levelAliases is null) return text;
        var hashIdx = text.IndexOf('#');
        var alias = hashIdx > 1 ? text[1..hashIdx] : text[1..];
        if (levelAliases.TryGetValue(alias, out var target))
            return hashIdx > 1 ? target + text[hashIdx..] : target;
        return text;
    }
}
