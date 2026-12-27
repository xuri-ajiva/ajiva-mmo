using System.Numerics;
using Engine.Common.Core.Ecs;

namespace Engine.Common.Core.Assets;

/// <summary>An entity of a prefab, with what it stands for.</summary>
/// <param name="Parent">Index of the part it is relative to, lower than its own, or -1.</param>
/// <param name="Prefab">
/// What the part stands for, or null for an entity of its own. The part's place is where that prefab goes, its scale is
/// that of the whole prefab, and its other components replace those of the prefab's first entity.
/// </param>
public readonly record struct PrefabPart(i32 Parent, IReadOnlyList<PrefabComponent> Components, PrefabData? Prefab = null);

/// <summary>Puts prefabs that contain others together into one flat list of entities, which can be spawned.</summary>
public static class PrefabNesting
{
    /// <param name="contained">Gives the prefabs that <paramref name="prefab"/> names, flat already.</param>
    /// <exception cref="InvalidDataException">A parent doesn't come before its child.</exception>
    public static PrefabData Flatten(PrefabData prefab, Func<AssetId, PrefabData> contained) =>
        prefab.Entities.All(entity => entity.Prefab.IsEmpty)
            ? prefab
            : Flatten([.. prefab.Entities.Select(entity => new PrefabPart(entity.Parent, entity.Components,
                entity.Prefab.IsEmpty ? null : contained(entity.Prefab)))]);

    /// <exception cref="InvalidDataException">A parent doesn't come before its child.</exception>
    public static PrefabData Flatten(IReadOnlyList<PrefabPart> parts)
    {
        List<PrefabEntity> entities = [];
        // The entity that stands for each part, and where the part is from there: a prefab's first entity needn't be
        // where the prefab was put.
        var heads = new (i32 Entity, Vector3 Position, Quaternion Rotation)[parts.Count];
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (part.Parent < -1 || part.Parent >= i)
                throw new InvalidDataException(
                    $"Entity {i} has parent {part.Parent}; a parent must come before its children, or be -1.");

            var parent = part.Parent < 0 ? (Entity: -1, Position: Vector3.Zero, Rotation: Quaternion.Identity) : heads[part.Parent];
            var (position, rotation, scale) = PrefabSpawner.LocalPlace(part.Components);
            var moved = parent.Position != Vector3.Zero || parent.Rotation != Quaternion.Identity;
            if (moved) (position, rotation) = (parent.Position + Vector3.Transform(position, parent.Rotation), parent.Rotation * rotation);

            if (part.Prefab is null)
            {
                heads[i] = (entities.Count, Vector3.Zero, Quaternion.Identity);
                entities.Add(new PrefabEntity(parent.Entity,
                    moved ? WithPlace(part.Components, position, rotation, scale) : part.Components));
                continue;
            }

            var first = entities.Count;
            var nested = part.Prefab.Entities;
            var places = new (Vector3 Position, Quaternion Rotation)[nested.Count];
            for (var j = 0; j < nested.Count; j++)
            {
                var (parentIndex, components, _) = nested[j];
                var own = PrefabSpawner.LocalPlace(components);
                var above = parentIndex < 0 ? (Position: Vector3.Zero, Rotation: Quaternion.Identity) : places[parentIndex];
                places[j] = (above.Position + Vector3.Transform(own.Position, above.Rotation), above.Rotation * own.Rotation);

                // The scale stretches the prefab along its own axes, which aren't those of a turned parent.
                var (at, turned) = parentIndex < 0
                    ? (position + Vector3.Transform(places[j].Position * scale, rotation), rotation * places[j].Rotation)
                    : (Vector3.Transform((places[j].Position - above.Position) * scale, Quaternion.Inverse(above.Rotation)), own.Rotation);
                if (j == 0)
                {
                    components = PrefabComponent.Replace(components, part.Components);
                    var back = Quaternion.Inverse(places[0].Rotation);
                    heads[i] = (first, Vector3.Transform(-places[0].Position * scale, back), back);
                }

                entities.Add(new PrefabEntity(parentIndex < 0 ? parent.Entity : first + parentIndex,
                    WithPlace(components, at, turned, own.Scale * scale)));
            }
        }

        return new PrefabData(entities);
    }

    private static IReadOnlyList<PrefabComponent> WithPlace(IReadOnlyList<PrefabComponent> components, Vector3 position,
        Quaternion rotation, Vector3 scale)
    {
        var known = components.FirstOrDefault(component => component.Type == Position.ComponentTypeId);
        var place = known.Data is null ? new Position(position) : ComponentTypes.Get<Position>().Read(known.Data) with { Value = position };
        return PrefabComponent.Replace(components,
        [
            PrefabComponent.Of(place), PrefabComponent.Of(new Rotation(Quaternion.Normalize(rotation))),
            PrefabComponent.Of(new Scale { Value = scale }),
        ]);
    }
}
