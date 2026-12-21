using System.Globalization;
using Client.Editor.Workspace;
using Common.Assets;

namespace Client.Editor.Assets;

/// <summary>
/// Resolves editor asset reference strings (<c>32-hex AssetId</c>, <c>@alias#mesh/Name</c>,
/// <c>relative.obj#material/Name</c>, or direct catalog keys) to their cooked <see cref="AssetId"/> for live
/// Shadow World previews.
/// </summary>
public static class AssetPreviewResolver
{
    public static AssetId Resolve(string? reference, string? documentFilePath = null,
        IReadOnlyDictionary<string, string>? levelAliases = null)
    {
        if (string.IsNullOrWhiteSpace(reference)) return default;
        var trimmed = reference.Trim();

        // 1. Direct 32-hex AssetId (e.g. dragged from Asset Browser -> Catalog).
        if (trimmed.Length == 32 &&
            u128.TryParse(trimmed, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var raw))
            return new AssetId(raw);

        // 2. Expand @alias prefix using LevelDocument.Assets if present.
        var expanded = trimmed;
        if (expanded.StartsWith('@') && levelAliases is not null)
        {
            var hashIdx = expanded.IndexOf('#');
            var alias = hashIdx > 1 ? expanded[1..hashIdx] : expanded[1..];
            if (levelAliases.TryGetValue(alias, out var target))
                expanded = hashIdx > 1 ? target + expanded[hashIdx..] : target;
        }

        // 3. Model-part reference: <relativeModelPath>#mesh/<Name> or #material/<Name>
        var split = expanded.IndexOf('#');
        if (split > 0)
        {
            var filePart = expanded[..split];
            var subPart = expanded[(split + 1)..];
            var keyPrefix = ModelKeyPrefix(filePart, documentFilePath);
            if (keyPrefix is not null)
            {
                if (subPart.StartsWith("mesh/", StringComparison.OrdinalIgnoreCase))
                {
                    var rest = subPart["mesh/".Length..];
                    // If already indexed (mesh/0/Cube), use as-is; otherwise default to index 0 (mesh/0/Cube).
                    var slash = rest.IndexOf('/');
                    if (slash > 0 && i32.TryParse(rest[..slash], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                        return AssetId.FromKey($"{keyPrefix}/mesh/{rest}");
                    return AssetId.FromKey($"{keyPrefix}/mesh/0/{rest}");
                }

                if (subPart.StartsWith("material/", StringComparison.OrdinalIgnoreCase))
                {
                    var matName = subPart["material/".Length..];
                    return AssetId.FromKey($"{keyPrefix}/material/{matName}");
                }
            }
        }

        // 4. Direct catalog key.
        return AssetId.FromKey(expanded);
    }

    private static string? ModelKeyPrefix(string filePart, string? documentFilePath)
    {
        var resourcesRoot = EditorPaths.FindResourcesRoot();
        string fullModelPath;
        if (Path.IsPathRooted(filePart))
        {
            fullModelPath = Path.GetFullPath(filePart);
        }
        else if (documentFilePath is not null && Path.GetDirectoryName(documentFilePath) is { } docDir)
        {
            fullModelPath = Path.GetFullPath(Path.Combine(docDir, filePart));
        }
        else
        {
            fullModelPath = Path.GetFullPath(Path.Combine(resourcesRoot, filePart));
        }

        var rel = Path.GetRelativePath(resourcesRoot, fullModelPath).Replace('\\', '/');
        if (rel.StartsWith("..", StringComparison.Ordinal)) return null;
        var dot = rel.LastIndexOf('.');
        if (dot > 0) rel = rel[..dot];
        return rel.ToLowerInvariant();
    }
}
