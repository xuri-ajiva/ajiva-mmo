using System.Numerics;
using Common.Ecs;

namespace Common.Assets;

/// <summary>Creates a prefab's entities in a world.</summary>
public static class PrefabSpawner
{
    /// <summary>
    /// Throws <see cref="InvalidDataException"/> when <paramref name="prefab"/> can't be spawned: no entities, a parent
    /// that doesn't come before its child, or a component type this build doesn't know or can't read.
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
    /// and <paramref name="rotation"/>; every entity gets a <see cref="Position"/> and <see cref="Rotation"/> in world
    /// space, and a <see cref="Scale"/> of one unless it has its own (scale isn't inherited). Components that don't
    /// exist on the world's side are skipped. The caller must have called
    /// <see cref="Validate"/>: a prefab that fails it can leave some of its entities created.
    /// </summary>
    /// <param name="group">See <see cref="EcsWorld.CreateEntity"/>.</param>
    public static EntityId[] Spawn(EcsWorld world, PrefabData prefab, Vector3 position, Quaternion rotation,
        EntityGroup group = default)
    {
        var entities = new EntityId[prefab.Entities.Count];
        var placements = new (Vector3 Position, Quaternion Rotation)[prefab.Entities.Count];
        for (var i = 0; i < entities.Length; i++)
        {
            var source = prefab.Entities[i];
            (Vector3 Position, Quaternion Rotation) parent =
                source.Parent < 0 ? (position, rotation) : placements[source.Parent];
            var local = new Position(Vector3.Zero);
            var localRotation = Quaternion.Identity;
            var scaled = false;
            var entity = entities[i] = world.CreateEntity(group);
            foreach (var component in source.Components)
            {
                if (component.Type == Position.ComponentTypeId)
                    local = ComponentTypes.Get<Position>().Read(component.Data);
                else if (component.Type == Rotation.ComponentTypeId)
                    localRotation = ComponentTypes.Get<Rotation>().Read(component.Data).Value;
                else if (ComponentTypes.Find(component.Type) is { } type && type.ExistsOn(world.Side))
                {
                    type.Set(world, entity, component.Data);
                    scaled |= component.Type == Scale.ComponentTypeId;
                }
            }

            if (!scaled) world.Store<Scale>().Set(entity, new Scale { Value = Vector3.One });

            placements[i] = (parent.Position + Vector3.Transform(local.Value, parent.Rotation),
                parent.Rotation * localRotation);
            world.Store<Position>().Set(entity, local with { Value = placements[i].Position });
            world.Store<Rotation>().Set(entity, new Rotation(placements[i].Rotation));
        }

        return entities;
    }
}
