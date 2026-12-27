using Engine.Common.Core.Ecs;
using MemoryPack;

namespace Engine.Common.Core.Assets;

/// <summary>
/// A cooked prefab: a list of entities, spawned by <see cref="PrefabSpawner"/>. The other prefabs in it, and assets the
/// components refer to (meshes, materials), are the prefab's dependencies in the catalog.
/// </summary>
[MemoryPackable]
public sealed partial record PrefabData(IReadOnlyList<PrefabEntity> Entities)
{
    /// <summary>The prefab with nothing in it that casts a shadow.</summary>
    public PrefabData WithoutShadows() =>
        new([.. Entities.Select(entity => entity with { Components = PrefabComponent.WithoutShadows(entity.Components) })]);
}

/// <param name="Parent">
/// Index of the parent entity, lower than this entity's own, or -1 for a root, which is placed at the spawn point.
/// <see cref="Position"/> and <see cref="Rotation"/> are relative to the parent.
/// </param>
/// <param name="Prefab">
/// The prefab that the entity stands for, if any, in its latest version (see <see cref="PrefabPart"/>).
/// <see cref="PrefabAssets.LoadAsync"/> puts it in.
/// </param>
[MemoryPackable]
public sealed partial record PrefabEntity(i32 Parent, IReadOnlyList<PrefabComponent> Components, AssetId Prefab = default);

/// <summary>A component as <see cref="ComponentType.ToData"/> stores it.</summary>
[MemoryPackable]
public readonly partial record struct PrefabComponent(ComponentTypeId Type, u8[] Data)
{
    public static PrefabComponent Of<T>(in T component) where T : struct, IEcsComponent<T> =>
        new(T.ComponentTypeId, ComponentTypes.Get<T>().ToData(component));

    /// <summary><paramref name="components"/> with <paramref name="replacing"/> instead of those of the same types.</summary>
    public static IReadOnlyList<PrefabComponent> Replace(IReadOnlyList<PrefabComponent> components, IReadOnlyList<PrefabComponent> replacing) =>
        replacing.Count == 0
            ? components
            : [.. components.Where(old => replacing.All(component => component.Type != old.Type)), .. replacing];

    /// <summary>The components with <see cref="Renderable.Shadows"/> off.</summary>
    public static IReadOnlyList<PrefabComponent> WithoutShadows(IReadOnlyList<PrefabComponent> components) =>
    [
        .. components.Select(component => component.Type == Renderable.ComponentTypeId
            ? Of(ComponentTypes.Get<Renderable>().Read(component.Data) with { Shadows = ShadowCasting.Off })
            : component),
    ];
}
