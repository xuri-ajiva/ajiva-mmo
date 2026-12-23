using System.Text.Json;
using Common.Physics;

namespace Server.Common.Assets.Cooking;

/// <summary>
/// Per-project asset manifest (<c>ajiva.project.json</c>) at the root of a project's source folder.
/// Holds the project's name and its <see cref="TagRegistry"/>; future editor and cooking defaults live here too.
/// </summary>
public sealed class AssetProject(string name, string rootDirectory, TagRegistry tags, IReadOnlyList<LayerPair>? ignoredLayers = null)
{
    public const string FileName = "ajiva.project.json";

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public string Name { get; } = name;
    public string RootDirectory { get; } = rootDirectory;
    public TagRegistry Tags { get; } = tags;

    /// <summary>Layers whose bodies pass through each other, from <c>"collision": { "ignore": [["Player", "Debris"]] }</c>.</summary>
    public IReadOnlyList<LayerPair> IgnoredLayers { get; } = ignoredLayers ?? [];

    public static AssetProject Load(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var rootDirectory = Path.GetDirectoryName(fullPath)!;
        using var stream = File.OpenRead(fullPath);
        return Load(stream, rootDirectory, fullPath);
    }

    public static AssetProject Load(Stream json, string rootDirectory, string sourceName = FileName)
    {
        try
        {
            using var document = JsonDocument.Parse(json, DocumentOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"{sourceName}: expected a JSON object.");

            var name = root.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException($"{sourceName}: \"name\" is required and must be a non-empty string.");

            TagRegistry tags;
            if (root.TryGetProperty("tags", out var tagsElement))
                tags = TagRegistry.ParseTagsElement(tagsElement, sourceName);
            else if (root.TryGetProperty("tagsFile", out var tagsFileElement) &&
                     tagsFileElement.ValueKind == JsonValueKind.String &&
                     tagsFileElement.GetString() is { Length: > 0 } relativeTags)
                tags = TagRegistry.Load(Path.GetFullPath(Path.Combine(rootDirectory, relativeTags)));
            else
                tags = TagRegistry.Empty;

            return new AssetProject(name, Path.GetFullPath(rootDirectory), tags, ReadIgnoredLayers(root, sourceName));
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{sourceName}: {e.Message}", e);
        }
    }

    private static List<LayerPair> ReadIgnoredLayers(JsonElement root, string sourceName)
    {
        List<LayerPair> ignored = [];
        if (!root.TryGetProperty("collision", out var collision) || !collision.TryGetProperty("ignore", out var pairs)) return ignored;
        foreach (var pair in pairs.EnumerateArray())
        {
            if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 2)
                throw new InvalidDataException($"{sourceName}: \"collision.ignore\" is a list of pairs of layers.");
            ignored.Add(new LayerPair(LayerOf(pair[0], sourceName), LayerOf(pair[1], sourceName)));
        }

        return ignored;
    }

    /// <summary>A layer by its name, or by its number for a game's own.</summary>
    /// <exception cref="InvalidDataException">There is no such layer.</exception>
    internal static CollisionLayer LayerOf(JsonElement source, string context)
    {
        if (source.ValueKind == JsonValueKind.Number && source.TryGetInt32(out var number) && number is >= 0 and < CollisionMatrix.LayerCount)
            return (CollisionLayer)number;
        if (source.ValueKind == JsonValueKind.String && Enum.GetNames<CollisionLayer>()
                .FirstOrDefault(name => name.Equals(source.GetString(), StringComparison.OrdinalIgnoreCase)) is { } known)
            return Enum.Parse<CollisionLayer>(known);
        throw new InvalidDataException(
            $"{context}: {source} is no layer; there are {string.Join(", ", Enum.GetNames<CollisionLayer>())} and the numbers up to {CollisionMatrix.LayerCount - 1}.");
    }

    /// <summary>
    /// Searches from <paramref name="startDirectory"/> upwards (optionally stopping at <paramref name="stopDirectory"/>)
    /// for <see cref="FileName"/>. Returns null if no project manifest exists above <paramref name="startDirectory"/>.
    /// </summary>
    public static AssetProject? FindUpwards(string startDirectory, string? stopDirectory = null, i32 maxDepth = 8)
    {
        var current = Path.GetFullPath(startDirectory);
        var stop = stopDirectory is null ? null : Path.GetFullPath(stopDirectory);
        for (var depth = 0; depth < maxDepth && current is not null; depth++)
        {
            var candidate = Path.Combine(current, FileName);
            if (File.Exists(candidate)) return Load(candidate);
            if (stop is not null && string.Equals(current, stop, StringComparison.OrdinalIgnoreCase)) break;
            current = Path.GetDirectoryName(current);
        }

        return null;
    }
}
