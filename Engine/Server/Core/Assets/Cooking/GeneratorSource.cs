using System.Numerics;
using System.Text.Json.Nodes;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Assets.Generation;
using Engine.Common.Core.Ecs;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>Where a generator runs that a level names; its <c>generate</c>.</summary>
public enum GenerateWhen : u8
{
    /// <summary>In the cook: everyone loads the result like any other level.</summary>
    Cook,

    /// <summary>On every server and client that loads it.</summary>
    Load,
}

/// <summary>An asset for a slot of a generator.</summary>
/// <param name="Parts">For a slot for geometry, what it is made of.</param>
public readonly record struct GeneratorAsset(AssetId Id, IReadOnlyList<GeneratorPart> Parts);

/// <summary>Reads what a level sets for a generator. Editors preview with this, so what they show is what a cook makes of it.</summary>
public static class GeneratorSource
{
    /// <param name="parameters">As in the level source.</param>
    /// <param name="resolve">The asset a reference names; null if it isn't known yet.</param>
    /// <returns>Null if an asset isn't known yet.</returns>
    /// <exception cref="InvalidDataException">There is no such generator, or it can't work with what is set.</exception>
    public static GeneratorData? Read(string name, JsonObject? parameters, Func<string, GeneratorSlotKind, GeneratorAsset?> resolve)
    {
        var generator = LevelGenerators.Get(name);
        var context = $"Generator '{generator.Name}'";
        foreach (var (key, _) in parameters ?? [])
            if (!generator.Fields.Any(field => field.Name == key))
                throw new InvalidDataException($"{context} has no '{key}', only {string.Join(", ", generator.Fields.Select(field => field.Name))}.");

        List<GeneratorValue> values = [];
        Dictionary<AssetId, GeneratorShape> shapes = [];
        var waits = false;
        foreach (var field in generator.Fields)
        {
            var set = parameters?[field.Name];
            switch (field)
            {
                case SlotField slot:
                    values.Add(new GeneratorValue(slot.Name, 0, Assets(slot, set)));
                    break;
                case NumberField number when set is not null:
                    values.Add(new GeneratorValue(number.Name, Number(number, set), []));
                    break;
                case FlagField flag when set is not null:
                    values.Add(new GeneratorValue(flag.Name, set is JsonValue json && json.TryGetValue<bool>(out var on)
                        ? on ? 1 : 0
                        : throw new InvalidDataException($"{context}: '{flag.Name}' has to be true or false."), []));
                    break;
            }
        }

        return waits ? null : new GeneratorData(generator.Name, values, [.. shapes.Values]);

        f32 Number(NumberField field, JsonNode set)
        {
            if (set is not JsonValue json || !json.TryGetValue<f32>(out var value))
            {
                if (!f32.TryParse(set.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture, out value))
                    throw new InvalidDataException($"{context}: '{field.Name}' has to be a number.");
            }

            if (!(value >= field.Min && value <= field.Max) || (field.IsWhole && value != MathF.Floor(value)))
                throw new InvalidDataException(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{context}: '{field.Name}' has to be a {(field.IsWhole ? "whole " : "")}number from {field.Min} to {field.Max}, not {value}."));
            return value;
        }

        IReadOnlyList<AssetId> Assets(SlotField field, JsonNode? set)
        {
            List<AssetId> assets = [];
            foreach (var reference in References(field, set))
            {
                if (string.IsNullOrWhiteSpace(reference)) continue;
                if (resolve(reference, field.Kind) is not { } asset)
                {
                    waits = true;
                    continue;
                }

                assets.Add(asset.Id);
                if (field.Kind != GeneratorSlotKind.Geometry || shapes.ContainsKey(asset.Id)) continue;
                if (asset.Parts.Count == 0) throw new InvalidDataException($"{context}: nothing of '{reference}' in '{field.Name}' can be seen.");
                shapes.Add(asset.Id, new GeneratorShape(asset.Id, asset.Parts));
            }

            if (assets.Count == 0 && !field.IsOptional && !waits)
                throw new InvalidDataException($"{context} needs something in '{field.Name}'.");
            return assets;
        }

        IEnumerable<string> References(SlotField field, JsonNode? set) => set switch
        {
            null => [],
            JsonArray many when field.IsMany => many.Select(item => Text(field, item)),
            _ => [Text(field, set)],
        };

        string Text(SlotField field, JsonNode? item) => item is JsonValue json && json.TryGetValue<string>(out var text)
            ? text
            : throw new InvalidDataException($"{context}: '{field.Name}' has to name {(field.IsMany ? "assets" : "an asset")}.");
    }

    public static IReadOnlyList<GeneratorPart> PartOf(AssetId mesh, (Vector3 Min, Vector3 Max) bounds) =>
        [new GeneratorPart(mesh, default, Matrix4x4.Identity, bounds.Min, bounds.Max, ShadowCasting.On, IsBody: true)];

    /// <summary>What a prefab looks like as fixed geometry.</summary>
    /// <param name="prefab">With the prefabs in it put in.</param>
    /// <param name="boundsOf">Of a mesh; null if they aren't known yet.</param>
    /// <returns>Null if bounds aren't known yet.</returns>
    public static IReadOnlyList<GeneratorPart>? PartsOf(PrefabData prefab, Func<AssetId, (Vector3 Min, Vector3 Max)?> boundsOf)
    {
        List<GeneratorPart> parts = [];
        var placements = new (Vector3 Position, Quaternion Rotation)[prefab.Entities.Count];
        for (var i = 0; i < prefab.Entities.Count; i++)
        {
            var entity = prefab.Entities[i];
            var parent = entity.Parent < 0 ? (Position: Vector3.Zero, Rotation: Quaternion.Identity) : placements[entity.Parent];
            var (position, rotation, scale) = (Vector3.Zero, Quaternion.Identity, Vector3.One);
            Renderable? look = null;
            var isBody = false;
            foreach (var component in entity.Components)
            {
                if (component.Type == Position.ComponentTypeId) position = ComponentTypes.Get<Position>().Read(component.Data).Value;
                else if (component.Type == Rotation.ComponentTypeId) rotation = ComponentTypes.Get<Rotation>().Read(component.Data).Value;
                else if (component.Type == Scale.ComponentTypeId) scale = ComponentTypes.Get<Scale>().Read(component.Data).Value;
                else if (component.Type == Renderable.ComponentTypeId) look = ComponentTypes.Get<Renderable>().Read(component.Data);
                else if (component.Type == RigidBody.ComponentTypeId) isBody = true;
            }

            position = parent.Position + Vector3.Transform(position, parent.Rotation);
            rotation = Quaternion.Normalize(parent.Rotation * rotation);
            placements[i] = (position, rotation);
            if (look is not { Mesh.IsEmpty: false } seen) continue;
            if (boundsOf(seen.Mesh) is not { } bounds) return null;
            parts.Add(new GeneratorPart(seen.Mesh, seen.Material, new LevelPlacement(position, rotation, scale).Matrix,
                bounds.Min, bounds.Max, seen.Shadows, isBody));
        }

        return parts;
    }
}
