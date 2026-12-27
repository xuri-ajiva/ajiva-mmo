using Engine.Editor.Documents;
using Engine.Editor.Workspace;
using Engine.Common.Core.Assets;
using Engine.Server.Core.Assets.Cooking;

namespace Engine.Editor.Assets;

/// <summary>What a document writes down for an asset that is dropped on it.</summary>
internal static class DroppedAsset
{
    /// <summary>
    /// The reference that finds the asset from the document's folder. Files are dragged by their path from the resources
    /// folder; an asset of the catalog keeps its id, so give its <see cref="FileOf"/> here where that should be written.
    /// </summary>
    /// <param name="documentPath">Null for a document without a file yet.</param>
    /// <param name="unsavedFolder">The resources folder in which documents of its kind are saved.</param>
    public static string ReferenceFrom(string? documentPath, string unsavedFolder, string dropped)
    {
        if (AssetPreviewResolver.TryParseDirectId(dropped, out _)) return dropped;
        var resources = EditorPaths.FindContentRoot();
        var folder = documentPath is not null ? Path.GetDirectoryName(documentPath)! : Path.Combine(resources, unsavedFolder);
        var (file, part) = Split(dropped);
        return Path.GetRelativePath(folder, Path.Combine(resources, file)).Replace('\\', '/') + part;
    }

    /// <summary>
    /// The same asset through the level's list of assets, which gets it if it isn't there yet, so that the list has
    /// everything the level uses and one change there changes it everywhere.
    /// </summary>
    /// <param name="nameOf">What the catalog calls an asset.</param>
    public static string ThroughAlias(LevelDocument level, string reference, Func<AssetId, string?> nameOf)
    {
        if (reference.Length == 0 || reference[0] == '@') return reference;
        var (target, part) = Split(reference);
        foreach (var (alias, known) in level.Assets)
            if (Same(known, target, level.FilePath)) return $"@{alias}{part}";

        var wanted = NameOf(target, nameOf).Replace('@', '-').Replace('#', '-');
        var free = wanted;
        for (var next = 2; level.Assets.ContainsKey(free) || level.Preload.ContainsKey(free); next++) free = $"{wanted}-{next}";
        level.Assets[free] = target;
        return $"@{free}{part}";
    }

    /// <summary>
    /// The project's file, and the part of it, that a published asset was cooked from, by its path from the resources
    /// folder, or what was dropped if there is none. A cook follows the changes of a file, and not those of the catalog,
    /// and an id means nothing to a store that the asset isn't in.
    /// </summary>
    public static string FileOf(string dropped, AssetType type, Func<AssetId, string?> nameOf)
    {
        if (!AssetPreviewResolver.TryParseDirectId(dropped, out var id) || nameOf(id) is not { Length: > 0 } key) return dropped;
        var resources = EditorPaths.FindContentRoot();
        if (type is AssetType.Mesh or AssetType.Material) return ModelSources.FindSource(resources, id, type, key) ?? dropped;
        if (type is not (AssetType.Level or AssetType.Prefab)) return dropped;
        var suffix = type == AssetType.Level ? LevelCooker.LevelSuffix : PrefabCooker.Suffix;
        var file = Directory.EnumerateFiles(resources, "*" + suffix, SearchOption.AllDirectories)
            .FirstOrDefault(file => AssetPreviewResolver.DefaultKey(file).Equals(key, StringComparison.OrdinalIgnoreCase));
        return file is null ? dropped : Path.GetRelativePath(resources, file).Replace('\\', '/');
    }

    /// <summary>What to call a node that is made of the asset.</summary>
    public static string NameOf(string reference, Func<AssetId, string?> nameOf)
    {
        var name = AssetPreviewResolver.TryParseDirectId(reference, out var id) ? nameOf(id)?.Trim() : Split(reference).Target;
        return string.IsNullOrEmpty(name) ? "asset" : AssetPreviewResolver.DefaultKey(name);
    }

    private static bool Same(string a, string b, string? documentPath)
    {
        if (a.Equals(b, StringComparison.OrdinalIgnoreCase)) return true;
        if (AssetPreviewResolver.TryParseDirectId(a, out _) || AssetPreviewResolver.TryParseDirectId(b, out _)) return false;
        return string.Equals(AssetPreviewResolver.ResolveFilePath(a, documentPath),
            AssetPreviewResolver.ResolveFilePath(b, documentPath), StringComparison.OrdinalIgnoreCase);
    }

    private static (string Target, string Part) Split(string reference)
    {
        var part = reference.IndexOf('#');
        return part < 0 ? (reference, "") : (reference[..part], reference[part..]);
    }
}
