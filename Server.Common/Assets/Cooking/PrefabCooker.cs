using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Common.Assets;
using Common.Ecs;
using MemoryPack;

namespace Server.Common.Assets.Cooking;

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
/// </summary>
[RequiresUnreferencedCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
[RequiresDynamicCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
/// <param name="known">The types of the assets already published, which prefabs may refer to by key.</param>
/// <param name="models">Cooks the models the prefab names by file; without it, only keys can be used.</param>
public sealed class PrefabCooker(
    CookSession session, IReadOnlyDictionary<AssetId, AssetType> known, ModelSources? models = null)
{
    private static readonly JsonSerializerOptions SourceOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private sealed record Source(EntitySource[]? Entities);

    private sealed record EntitySource(i32 Parent = -1, Dictionary<string, JsonElement>? Components = null);

    /// <param name="key">The prefab's key; its id is <c>AssetId.FromKey($"{key}/prefab")</c>.</param>
    /// <exception cref="InvalidDataException">The source is malformed or refers to something unknown.</exception>
    public AssetId Cook(string path, string key)
    {
        using var stream = File.OpenRead(path);
        return Cook(stream, key, Path.GetDirectoryName(Path.GetFullPath(path)));
    }

    /// <inheritdoc cref="Cook(string, string)"/>
    /// <param name="directory">Where model files the prefab names are looked up.</param>
    public AssetId Cook(Stream json, string key, string? directory = null)
    {
        var references = new Dictionary<AssetId, string>();
        var componentOptions = CreateComponentOptions(references, reference => Resolve(key, directory, reference));

        Source source;
        try
        {
            source = JsonSerializer.Deserialize<Source>(json, SourceOptions)
                     ?? throw new InvalidDataException("The prefab source is empty.");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"Prefab {key}: {e.Message}", e);
        }

        var sourceEntities = source.Entities ?? [];
        var entities = new PrefabEntity[sourceEntities.Length];
        for (var i = 0; i < entities.Length; i++)
        {
            var entity = sourceEntities[i];
            var components = ReadComponents(entity.Components, $"Prefab {key}, entity {i}", componentOptions);
            entities[i] = new PrefabEntity(entity.Parent, components);
        }

        var prefab = new PrefabData(entities);
        PrefabSpawner.Validate(prefab);

        var id = AssetId.FromKey($"{key}/prefab");
        session.Add(new AssetEntry(id, AssetType.Prefab, key,
            [session.WriteBlob(AssetChannels.Logic, 0, MemoryPackSerializer.Serialize(prefab))],
            [.. references.Select(reference => new AssetDependency(reference.Key, Channels(key, reference)))]));
        return id;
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
