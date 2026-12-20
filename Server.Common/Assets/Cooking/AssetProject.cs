using System.Text.Json;

namespace Server.Common.Assets.Cooking;

/// <summary>
/// Per-project asset manifest (<c>ajiva.project.json</c>) at the root of a project's source folder.
/// Holds the project's name and its <see cref="TagRegistry"/>; future editor and cooking defaults live here too.
/// </summary>
public sealed class AssetProject(string name, string rootDirectory, TagRegistry tags)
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

            return new AssetProject(name, Path.GetFullPath(rootDirectory), tags);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{sourceName}: {e.Message}", e);
        }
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
