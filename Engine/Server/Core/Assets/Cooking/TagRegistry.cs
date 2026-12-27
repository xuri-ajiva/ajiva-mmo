using System.Text.Json;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>
/// Central registry of allowed level tags loaded from <c>tags.json</c>. Levels fail to cook when they use a tag not in
/// the registry unless new tags are explicitly permitted.
/// </summary>
public sealed class TagRegistry
{
    public const string FileName = "tags.json";

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly Dictionary<string, string> _tags;

    public TagRegistry(IEnumerable<string> tags)
    {
        _tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in tags)
        {
            var trimmed = tag.Trim();
            if (trimmed.Length == 0) throw new InvalidDataException("Tag names must not be empty.");
            _tags[trimmed] = "";
        }
    }

    private TagRegistry(Dictionary<string, string> tags) => _tags = tags;

    public static TagRegistry Empty { get; } = new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    public IReadOnlyDictionary<string, string> Tags => _tags;

    public bool Contains(string tag) => _tags.ContainsKey(tag);

    /// <summary>Loads <c>tags.json</c>: supports <c>{ "tags": ["a", "b"] }</c> or <c>{ "tags": { "a": "desc" } }</c>.</summary>
    public static TagRegistry Load(string path)
    {
        using var stream = File.OpenRead(path);
        return Load(stream, path);
    }

    public static TagRegistry Load(Stream json, string sourceName = FileName)
    {
        try
        {
            using var document = JsonDocument.Parse(json, DocumentOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tags", out var tagsElement))
                throw new InvalidDataException($"{sourceName}: expected a JSON object with a \"tags\" property.");

            return ParseTagsElement(tagsElement, sourceName);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{sourceName}: {e.Message}", e);
        }
    }

    internal static TagRegistry ParseTagsElement(JsonElement tagsElement, string sourceName)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        switch (tagsElement.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in tagsElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } name)
                        throw new InvalidDataException($"{sourceName}: every tag in \"tags\" must be a non-empty string.");
                    tags[name.Trim()] = "";
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in tagsElement.EnumerateObject())
                {
                    var name = property.Name.Trim();
                    if (name.Length == 0)
                        throw new InvalidDataException($"{sourceName}: tag names must not be empty.");
                    if (property.Value.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException($"{sourceName}: description for tag '{name}' must be a string.");
                    tags[name] = property.Value.GetString() ?? "";
                }

                break;
            default:
                throw new InvalidDataException($"{sourceName}: \"tags\" must be an array of strings or an object of tag descriptions.");
        }

        return new TagRegistry(tags);
    }

    /// <summary>
    /// Searches from <paramref name="startDirectory"/> up to <paramref name="stopDirectory"/> (inclusive) for
    /// <see cref="FileName"/>. Returns null if none is found.
    /// </summary>
    public static TagRegistry? FindUpwards(string startDirectory, string? stopDirectory = null)
    {
        var current = Path.GetFullPath(startDirectory);
        var stop = stopDirectory is null ? null : Path.GetFullPath(stopDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current, FileName);
            if (File.Exists(candidate)) return Load(candidate);
            if (stop is not null && string.Equals(current, stop, StringComparison.OrdinalIgnoreCase)) break;
            current = Path.GetDirectoryName(current);
        }

        return null;
    }

    /// <summary>Validates <paramref name="tags"/> and returns them normalized, or null when empty.</summary>
    public string[]? Validate(string[]? tags, string context, bool allowNewTags, ILogger? logger)
    {
        if (tags is not { Length: > 0 }) return null;
        var result = new string[tags.Length];
        for (var i = 0; i < tags.Length; i++)
        {
            var tag = tags[i]?.Trim() ?? "";
            if (tag.Length == 0)
                throw new InvalidDataException($"{context}: tag at index {i} is empty.");
            if (!_tags.ContainsKey(tag))
            {
                if (allowNewTags)
                {
                    _tags[tag] = "";
                    logger?.LogWarning("{Context}: accepting unregistered tag '{Tag}' (--allow-new-tags)", context, tag);
                }
                else
                {
                    var known = _tags.Count == 0
                        ? $"no {AssetProject.FileName} or {FileName} tag registry was loaded"
                        : $"known tags: {string.Join(", ", _tags.Keys.Order(StringComparer.OrdinalIgnoreCase))}";
                    throw new InvalidDataException(
                        $"{context}: unknown tag '{tag}' ({known}). Add it to {AssetProject.FileName} or pass --allow-new-tags.");
                }
            }

            result[i] = tag;
        }

        return result;
    }
}
