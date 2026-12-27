using System.Numerics;
using Engine.Common.Core.Ecs;

namespace Engine.Common.Core.Assets;

/// <summary>Creates a prefab's entities in a world.</summary>
public static class PrefabSpawner
{
    /// <summary>
    /// Throws <see cref="InvalidDataException"/> when <paramref name="prefab"/> can't be spawned: no entities, a parent
    /// that doesn't come before its child, another prefab that hasn't been put in, or a component type this build
    /// doesn't know or can't read.
    /// </summary>
    public static void Validate(PrefabData prefab)
    {
        if (prefab.Entities.Count == 0)
            throw new InvalidDataException("The prefab has no entities.");
        for (var i = 0; i < prefab.Entities.Count; i++)
        {
            var entity = prefab.Entities[i];
            if (entity.Parent < -1 || entity.Parent >= i)
                throw new InvalidDataException(
                    $"Entity {i} has parent {entity.Parent}; a parent must come before its children, or be -1.");
            if (!entity.Prefab.IsEmpty)
                throw new InvalidDataException($"Entity {i} is the prefab {entity.Prefab}, which hasn't been put in.");
            foreach (var component in entity.Components)
            {
                if (ComponentTypes.Find(component.Type) is not { Serializable: true })
                    throw new InvalidDataException(
                        $"Entity {i} has component type {component.Type}, which this build doesn't know or can't read.");
            }
        }
    }

    /// <summary>
    /// Creates the prefab's entities and returns them in prefab order. Roots are placed at <paramref name="position"/>
    /// and <paramref name="rotation"/>; every entity gets a <see cref="Position"/>, a <see cref="Rotation"/> and a
    /// <see cref="Scale"/> in world space (see <see cref="Place"/>). Components that don't
    /// exist on the world's side are skipped. The caller must have called
    /// <see cref="Validate"/>: a prefab that fails it can leave some of its entities created.
    /// </summary>
    /// <param name="group">See <see cref="EcsWorld.CreateEntity"/>.</param>
    /// <param name="scale">Of the whole prefab; null for one.</param>
    /// <param name="overrides">Set on the first entity after its own components, which they replace.</param>
    /// <param name="wanted">Takes where an entity would be; those it refuses are left out of the world and the result. Null takes all.</param>
    public static EntityId[] Spawn(EcsWorld world, PrefabData prefab, Vector3 position, Quaternion rotation,
        EntityGroup group = default, Vector3? scale = null, IReadOnlyList<PrefabComponent>? overrides = null,
        Func<Position, bool>? wanted = null)
    {
        var places = Places(prefab, position, rotation, scale ?? Vector3.One);
        List<EntityId> entities = [with(places.Length)];
        for (var i = 0; i < places.Length; i++)
        {
            if (wanted?.Invoke(places[i].Position) == false) continue;
            var entity = world.CreateEntity(group);
            SetComponents(world, entity, prefab.Entities[i].Components);
            if (i == 0 && overrides is not null) SetComponents(world, entity, overrides);
            SetPlace(world, entity, places[i]);
            entities.Add(entity);
        }

        return [.. entities];
    }

    /// <summary>
    /// Sets where the entities <see cref="Spawn"/> made of <paramref name="prefab"/> are. An entity's own scale isn't
    /// inherited by its children; <paramref name="scale"/> applies to all of them and to the distances between them.
    /// </summary>
    public static void Place(EcsWorld world, PrefabData prefab, ReadOnlySpan<EntityId> entities, Vector3 position,
        Quaternion rotation, Vector3 scale)
    {
        var places = Places(prefab, position, rotation, scale);
        for (var i = 0; i < entities.Length; i++) SetPlace(world, entities[i], places[i]);
    }

    private static void SetPlace(EcsWorld world, EntityId entity, in (Position Position, Rotation Rotation, Scale Scale) place)
    {
        world.Store<Position>().Set(entity, place.Position);
        world.Store<Rotation>().Set(entity, place.Rotation);
        world.Store<Scale>().Set(entity, place.Scale);
    }

    /// <summary>Where each of the prefab's entities is in the world.</summary>
    private static (Position Position, Rotation Rotation, Scale Scale)[] Places(PrefabData prefab, Vector3 position,
        Quaternion rotation, Vector3 scale)
    {
        var placements = new (Vector3 Position, Quaternion Rotation)[prefab.Entities.Count];
        var places = new (Position, Rotation, Scale)[placements.Length];
        for (var i = 0; i < places.Length; i++)
        {
            var source = prefab.Entities[i];
            (Vector3 Position, Quaternion Rotation) parent =
                source.Parent < 0 ? (Vector3.Zero, Quaternion.Identity) : placements[source.Parent];
            var (local, localRotation, localScale) = PlaceOf(source.Components);
            placements[i] = (parent.Position + Vector3.Transform(local.Value, parent.Rotation),
                parent.Rotation * localRotation);
            places[i] = (local with { Value = position + Vector3.Transform(placements[i].Position * scale, rotation) },
                new Rotation(rotation * placements[i].Rotation), new Scale { Value = localScale * scale });
        }

        return places;
    }

    /// <summary>Where components put an entity relative to its parent.</summary>
    public static (Vector3 Position, Quaternion Rotation, Vector3 Scale) LocalPlace(IReadOnlyList<PrefabComponent> components)
    {
        var (position, rotation, scale) = PlaceOf(components);
        return (position.Value, rotation, scale);
    }

    private static (Position Position, Quaternion Rotation, Vector3 Scale) PlaceOf(IReadOnlyList<PrefabComponent> components)
    {
        var position = new Position(Vector3.Zero);
        var rotation = Quaternion.Identity;
        var scale = Vector3.One;
        foreach (var component in components)
        {
            if (component.Type == Position.ComponentTypeId)
                position = ComponentTypes.Get<Position>().Read(component.Data);
            else if (component.Type == Rotation.ComponentTypeId)
                rotation = ComponentTypes.Get<Rotation>().Read(component.Data).Value;
            else if (component.Type == Scale.ComponentTypeId)
                scale = ComponentTypes.Get<Scale>().Read(component.Data).Value;
        }

        return (position, rotation, scale);
    }

    /// <summary>Sets every component but the entity's place, skipping those that don't exist on the world's side.</summary>
    public static void SetComponents(EcsWorld world, EntityId entity, IReadOnlyList<PrefabComponent> components)
    {
        foreach (var component in components)
        {
            if (component.Type == Position.ComponentTypeId || component.Type == Rotation.ComponentTypeId ||
                component.Type == Scale.ComponentTypeId) continue;
            if (ComponentTypes.Find(component.Type) is { } type && type.ExistsOn(world.Side))
                type.Set(world, entity, component.Data);
        }
    }
}
