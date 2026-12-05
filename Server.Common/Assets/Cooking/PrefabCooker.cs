using System.Diagnostics.CodeAnalysis;
using System.Numerics;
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
///         "Renderable": { "Mesh": "props/cube/mesh/0/Cube", "Material": "props/cube/material/Crate" } } },
///     { "parent": 0, "components": { "Position": { "Value": [0, 1, 0] } } } ] }
/// </code>
/// Components are named by type name (the full name when the short one is ambiguous), fields as in the struct.
/// <see cref="Vector3"/> is <c>[x, y, z]</c>, <see cref="Quaternion"/> <c>[x, y, z, w]</c>, an <see cref="AssetId"/>
/// the key it was cooked from. Referenced assets must be in the catalog the prefab is cooked into.
/// </summary>
[RequiresUnreferencedCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
[RequiresDynamicCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
public sealed class PrefabCooker(CookSession session, AssetCatalog? catalog)
{
    private static readonly JsonSerializerOptions SourceOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly Lazy<Dictionary<string, ComponentType?>> ByName = new(() =>
    {
        var byName = new Dictionary<string, ComponentType?>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in ComponentTypes.All.Where(type => type.Serialize is not null))
        {
            byName[type.Name] = type;
            var shortName = type.Name[(type.Name.LastIndexOf('.') + 1)..];
            byName[shortName] = byName.ContainsKey(shortName) ? null : type;
        }

        return byName;
    });

    private sealed record Source(EntitySource[]? Entities);

    private sealed record EntitySource(i32 Parent = -1, Dictionary<string, JsonElement>? Components = null);

    /// <param name="key">The prefab's key; its id is <c>AssetId.FromKey($"{key}/prefab")</c>.</param>
    /// <exception cref="InvalidDataException">The source is malformed or refers to something unknown.</exception>
    public AssetId Cook(string path, string key)
    {
        using var stream = File.OpenRead(path);
        return Cook(stream, key);
    }

    /// <inheritdoc cref="Cook(string, string)"/>
    public AssetId Cook(Stream json, string key)
    {
        var references = new Dictionary<AssetId, string>();
        var componentOptions = new JsonSerializerOptions(SourceOptions)
        {
            IncludeFields = true,
            Converters = { new Vector3Converter(), new QuaternionConverter(), new AssetIdConverter(references) },
        };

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
            var components = new List<PrefabComponent>();
            foreach (var (name, value) in entity.Components ?? [])
            {
                var type = ByName.Value.GetValueOrDefault(name) ?? throw new InvalidDataException(
                    ByName.Value.ContainsKey(name)
                        ? $"Prefab {key}, entity {i}: component name {name} is ambiguous; use the full name."
                        : $"Prefab {key}, entity {i}: no storable component is called {name}.");
                object component;
                try
                {
                    component = value.Deserialize(type.ClrType, componentOptions)
                                ?? throw new InvalidDataException($"Prefab {key}, entity {i}: {name} is null.");
                }
                catch (JsonException e)
                {
                    throw new InvalidDataException($"Prefab {key}, entity {i}, {name}: {e.Message}", e);
                }

                components.Add(new PrefabComponent(type.Id, type.Serialize!(component)));
            }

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

    /// <summary>Who needs a referenced asset, from its type: a worker needs a mesh's collision, a client the rest.</summary>
    private AssetChannels Channels(string key, KeyValuePair<AssetId, string> reference)
    {
        var entry = session.Entries.FirstOrDefault(entry => entry.Id == reference.Key);
        if (entry is null && catalog?.TryGet(reference.Key, out var cataloged) == true) entry = cataloged;
        return entry?.Type switch
        {
            null => throw new InvalidDataException(
                $"Prefab {key} refers to {reference.Value} ({reference.Key}), which is not in the catalog."),
            AssetType.Mesh => AssetChannels.Render | AssetChannels.Collision,
            AssetType.Material or AssetType.Texture or AssetType.Shader => AssetChannels.Render,
            _ => AssetChannels.All,
        };
    }

    private sealed class AssetIdConverter(Dictionary<AssetId, string> references) : JsonConverter<AssetId>
    {
        public override AssetId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var key = reader.GetString();
            if (string.IsNullOrEmpty(key)) return default;
            var id = AssetId.FromKey(key);
            references[id] = key;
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
