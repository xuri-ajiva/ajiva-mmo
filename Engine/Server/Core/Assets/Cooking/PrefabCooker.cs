using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using MemoryPack;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>
/// Cooks a prefab source (<c>*.prefab.json</c>) into a <see cref="AssetType.Prefab"/> asset: a
/// <see cref="PrefabData"/> blob on the <see cref="AssetChannels.Logic"/> channel, depending on every asset its
/// components refer to. The source looks like this:
/// <code>
/// { "entities": [
///     { "components": {
///         "Velocity": { "Angular": [0, 0, 1] },
///         "Renderable": { "Mesh": "cube.obj#mesh/Cube", "Material": "props/cube/material/Crate" } } },
///     { "parent": 0, "components": { "Position": { "Value": [0, 1, 0] } } } ] }
/// </code>
/// Components are named by type name (the full name when the short one is ambiguous), fields as in the struct.
/// <see cref="Vector3"/> is <c>[x, y, z]</c>, <see cref="Quaternion"/> <c>[x, y, z, w]</c>, enums are names. An <see cref="AssetId"/>
/// is a model file relative to the prefab and a part of it (<c>cube.obj#mesh/Cube</c>, see
/// <see cref="ModelSources.Resolve"/>) or a material file (<see cref="MaterialCooker"/>), which are cooked into the same
/// session, or the key an asset was cooked from, which must be among the <paramref name="known"/> assets or cooked in
/// the same session.
/// <para>An entity can be another prefab, <c>{ "parent": 0, "prefab": "lamp.prefab.json", "components": { … } }</c>:
/// a file relative to this one or the key or id of a published prefab. It stays a reference:
/// whoever loads the prefab gets the latest version of what is in it (<see cref="PrefabAssets"/>).</para>
/// </summary>
[RequiresUnreferencedCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
[RequiresDynamicCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
/// <param name="known">The types of the assets already published, which prefabs may refer to by key.</param>
/// <param name="models">Cooks the models the prefab names by file; without it, only keys can be used.</param>
/// <param name="published">Reads a prefab of the catalog, for those that others contain; null if none can be read.</param>
public sealed class PrefabCooker(
    CookSession session, IReadOnlyDictionary<AssetId, AssetType> known, ModelSources? models = null,
    Func<AssetId, PrefabData>? published = null)
{
    public const string Suffix = ".prefab.json";

    /// <summary>What a prefab is made of and what that needs, before it is an asset.</summary>
    /// <param name="Flat">With the prefabs in it put in, as it is now.</param>
    private sealed record Content(PrefabData Data, PrefabData Flat, IReadOnlyDictionary<AssetId, AssetChannels> Dependencies);

    private readonly Dictionary<string, Content> _read = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reading = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AssetId> _cooked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<AssetId, Content> _contents = [];

    private static readonly JsonSerializerOptions SourceOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private sealed record Source(EntitySource[]? Entities);

    private sealed record EntitySource(i32 Parent = -1, string? Prefab = null, Dictionary<string, JsonElement>? Components = null);

    /// <param name="key">The prefab's key; its id is <c>AssetId.FromKey($"{key}/prefab")</c>.</param>
    /// <remarks>A file is cooked once per session; asking for it again gives what it was the first time.</remarks>
    /// <exception cref="InvalidDataException">The source is malformed or refers to something unknown.</exception>
    public AssetId Cook(string path, string key)
    {
        var full = Path.GetFullPath(path);
        if (_cooked.TryGetValue(full, out var before)) return before;
        var content = ReadFile(full);
        var id = IdOf(key);
        _contents[id] = content;
        return _cooked[full] = session.Keeps(id) ? id : Add(content, key);
    }

    public static AssetId IdOf(string key) => AssetId.FromKey($"{key}/prefab");

    /// <summary>The prefab files that are in this one, directly.</summary>
    /// <exception cref="InvalidDataException">The source is malformed.</exception>
    public IReadOnlyList<string> FilesIn(string path)
    {
        using var stream = File.OpenRead(path);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return
        [
            .. (Parse(stream, path).Entities ?? []).Select(entity => entity.Prefab)
                .Where(reference => reference?.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase) == true)
                .Select(reference => FileOf(reference!, directory)),
        ];
    }

    private string FileOf(string reference, string directory) =>
        Path.GetFullPath(models?.Find(reference, directory) ?? Path.Combine(directory, reference));

    /// <inheritdoc cref="Cook(string, string)"/>
    /// <param name="directory">Where model files the prefab names are looked up.</param>
    public AssetId Cook(Stream json, string key, string? directory = null) => Add(Read(json, key, directory), key);

    /// <summary>Whether <see cref="DataOf"/> knows the prefab: it was cooked in this session, or read from its file and kept.</summary>
    internal bool HasDataOf(AssetId prefab) => _contents.ContainsKey(prefab) || session.Contains(prefab);

    /// <summary>The prefab with those in it put in.</summary>
    internal PrefabData DataOf(AssetId prefab) =>
        _contents.TryGetValue(prefab, out var content) ? content.Flat : Load(prefab, prefab.ToString());

    private AssetId Add(Content content, string key)
    {
        var id = IdOf(key);
        session.Add(new AssetEntry(id, AssetType.Prefab, key,
            [session.WriteBlob(AssetChannels.Logic, 0, MemoryPackSerializer.Serialize(content.Data))],
            [.. content.Dependencies.Select(dependency => new AssetDependency(dependency.Key, dependency.Value))]));
        return id;
    }

    private Content ReadFile(string full)
    {
        if (_read.TryGetValue(full, out var before)) return before;
        if (!_reading.Add(full)) throw new InvalidDataException($"The prefab {full} contains itself.");
        try
        {
            using var stream = File.OpenRead(full);
            return _read[full] = Read(stream, KeyOf(full), Path.GetDirectoryName(full));
        }
        finally
        {
            _reading.Remove(full);
        }
    }

    private static string KeyOf(string file) => Path.GetFileName(file)[..^Suffix.Length].ToLowerInvariant();

    private PrefabData Load(AssetId id, string reference)
    {
        if (session.Entries.FirstOrDefault(entry => entry.Id == id) is { } cooked)
        {
            if (cooked.Type != AssetType.Prefab) throw new InvalidDataException($"{reference} is a {cooked.Type}, not a prefab.");
            var blob = cooked.Blobs.Single(blob => blob.Channel == AssetChannels.Logic);
            return PrefabNesting.Flatten(MemoryPackSerializer.Deserialize<PrefabData>(BlobContent.Read(session.Store, blob))!,
                contained => DataOf(contained));
        }

        if (!known.TryGetValue(id, out var type))
            throw new InvalidDataException($"There is neither a file nor a published prefab {reference}.");
        if (type != AssetType.Prefab) throw new InvalidDataException($"{reference} is a {type}, not a prefab.");
        if (published is null) throw new InvalidDataException($"The published prefab {reference} can't be read here; name its file.");
        return published(id);
    }

    /// <summary>A prefab in another one. A file is cooked too, for the reference to lead somewhere.</summary>
    private AssetId Nested(string reference, string key, string? directory)
    {
        if (reference.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase))
        {
            if (directory is null)
                throw new InvalidDataException($"Prefab {key} contains the file {reference}, but no source folder was given.");
            var full = FileOf(reference, directory);
            return File.Exists(full)
                ? Cook(full, KeyOf(full))
                : throw new InvalidDataException($"Prefab {key} contains {reference}, which does not exist.");
        }

        var id = Resolve(key, directory, reference);
        if (id == IdOf(key)) throw new InvalidDataException($"The prefab {key} contains itself.");
        return id;
    }

    private static Source Parse(Stream json, string key)
    {
        try
        {
            return JsonSerializer.Deserialize<Source>(json, SourceOptions)
                   ?? throw new InvalidDataException("The prefab source is empty.");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"Prefab {key}: {e.Message}", e);
        }
    }

    private Content Read(Stream json, string key, string? directory)
    {
        var dependencies = new Dictionary<AssetId, AssetChannels>();
        var references = new Dictionary<AssetId, string>();
        var componentOptions = CreateComponentOptions(references, reference => Resolve(key, directory, reference));

        var sourceEntities = Parse(json, key).Entities ?? [];
        var entities = new PrefabEntity[sourceEntities.Length];
        var contained = new Dictionary<AssetId, PrefabData>();
        for (var i = 0; i < entities.Length; i++)
        {
            var entity = sourceEntities[i];
            var components = ReadComponents(entity.Components, $"Prefab {key}, entity {i}", componentOptions);
            AssetId nested = default;
            if (!string.IsNullOrWhiteSpace(entity.Prefab))
            {
                nested = Nested(entity.Prefab, key, directory);
                contained[nested] = _contents.TryGetValue(nested, out var content) ? content.Flat : Load(nested, entity.Prefab);
                dependencies[nested] = AssetChannels.All;
            }

            entities[i] = new PrefabEntity(entity.Parent, components, nested);
        }

        var prefab = new PrefabData(entities);
        var flat = PrefabNesting.Flatten(prefab, id => contained[id]);
        PrefabSpawner.Validate(flat);
        foreach (var reference in references)
            dependencies[reference.Key] = dependencies.GetValueOrDefault(reference.Key) | Channels(key, reference);
        return new Content(prefab, flat, dependencies);
    }

    internal static JsonSerializerOptions CreateComponentOptions(
        Dictionary<AssetId, string> references, Func<string, AssetId> resolveAsset) => new(SourceOptions)
    {
        IncludeFields = true,
        Converters =
        {
            new Vector3Converter(), new QuaternionConverter(), new JsonStringEnumConverter(),
            new AssetIdConverter(references, resolveAsset),
        },
    };

    internal static List<PrefabComponent> ReadComponents(
        Dictionary<string, JsonElement>? source, string context, JsonSerializerOptions componentOptions)
    {
        var components = new List<PrefabComponent>();
        foreach (var (name, value) in source ?? [])
        {
            ComponentType? type;
            try
            {
                type = ComponentTypes.Find(name);
            }
            catch (AmbiguousMatchException e)
            {
                throw new InvalidDataException($"{context}: {e.Message}", e);
            }

            if (type is not { Serializable: true })
                throw new InvalidDataException($"{context}: no storable component is called {name}.");
            object component;
            try
            {
                component = value.Deserialize(type.ClrType, componentOptions)
                            ?? throw new InvalidDataException($"{context}: {name} is null.");
            }
            catch (JsonException e)
            {
                throw new InvalidDataException($"{context}, {name}: {e.Message}", e);
            }

            components.Add(new PrefabComponent(type.Id, type.ToData(component)));
        }

        return components;
    }

    private AssetId Resolve(string key, string? directory, string reference)
    {
        if (reference.Length == 32 &&
            u128.TryParse(reference, System.Globalization.NumberStyles.AllowHexSpecifier,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            return new AssetId(parsed);

        if (MaterialCooker.IsMaterial(reference) && models is not null) return models.CookMaterial(reference, directory);

        var hash = reference.IndexOf('#');
        if (hash < 0 || !ModelSources.IsModel(reference[..hash])) return AssetId.FromKey(reference);
        if (models is null || directory is null)
            throw new InvalidDataException(
                $"Prefab {key} names the model file in {reference}, but no source folder was given to cook it from.");
        return models.ResolveRelative(reference[..hash], directory, reference[(hash + 1)..]);
    }

    /// <summary>Who needs a referenced asset, from its type: a worker needs a mesh's collision, a client the rest.</summary>
    private AssetChannels Channels(string key, KeyValuePair<AssetId, string> reference)
    {
        var type = session.Entries.FirstOrDefault(entry => entry.Id == reference.Key)?.Type;
        if (type is null && known.TryGetValue(reference.Key, out var published)) type = published;
        return type switch
        {
            null => throw new InvalidDataException(
                $"Prefab {key} refers to {reference.Value} ({reference.Key}), which is not in the catalog."),
            AssetType.Mesh => AssetChannels.Render | AssetChannels.Collision,
            AssetType.Material or AssetType.Texture or AssetType.Shader => AssetChannels.Render,
            _ => AssetChannels.All,
        };
    }

    private sealed class AssetIdConverter(Dictionary<AssetId, string> references, Func<string, AssetId> resolve)
        : JsonConverter<AssetId>
    {
        public override AssetId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var reference = reader.GetString();
            if (string.IsNullOrEmpty(reference)) return default;
            var id = resolve(reference);
            references[id] = reference;
            return id;
        }

        public override void Write(Utf8JsonWriter writer, AssetId value, JsonSerializerOptions options) =>
            throw new NotSupportedException("Prefab sources are only read.");
    }

    private sealed class Vector3Converter : JsonConverter<Vector3>
    {
        public override Vector3 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            Span<f32> values = stackalloc f32[3];
            ReadArray(ref reader, values);
            return new Vector3(values);
        }

        public override void Write(Utf8JsonWriter writer, Vector3 value, JsonSerializerOptions options) =>
            throw new NotSupportedException("Prefab sources are only read.");
    }

    private sealed class QuaternionConverter : JsonConverter<Quaternion>
    {
        public override Quaternion Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            Span<f32> values = stackalloc f32[4];
            ReadArray(ref reader, values);
            return Quaternion.Normalize(new Quaternion(values[0], values[1], values[2], values[3]));
        }

        public override void Write(Utf8JsonWriter writer, Quaternion value, JsonSerializerOptions options) =>
            throw new NotSupportedException("Prefab sources are only read.");
    }

    private static void ReadArray(ref Utf8JsonReader reader, scoped Span<f32> values)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException($"Expected an array of {values.Length} numbers.");
        var count = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (count == values.Length || reader.TokenType != JsonTokenType.Number)
                throw new JsonException($"Expected an array of {values.Length} numbers.");
            values[count++] = reader.GetSingle();
        }

        if (count != values.Length)
            throw new JsonException($"Expected an array of {values.Length} numbers.");
    }
}
