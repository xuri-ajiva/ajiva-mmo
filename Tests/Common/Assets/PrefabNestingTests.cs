using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Common.Assets;

public sealed class PrefabNestingTests
{
    private static readonly Quaternion Turned = Quaternion.Normalize(new Quaternion(0.2f, 0.5f, -0.1f, 0.8f));

    private static PrefabComponent[] At(Vector3 position, Quaternion? rotation = null, Vector3? scale = null) =>
    [
        PrefabComponent.Of(new Position(position)), PrefabComponent.Of(new Rotation(rotation ?? Quaternion.Identity)),
        PrefabComponent.Of(new Scale { Value = scale ?? Vector3.One }),
    ];

    private static (Vector3 Position, Quaternion Rotation, Vector3 Scale)[] Places(PrefabData prefab, Vector3 position, Quaternion rotation,
        Vector3? scale = null)
    {
        var world = new EcsWorld(EcsSide.Server);
        return
        [
            .. PrefabSpawner.Spawn(world, prefab, position, rotation, scale: scale).Select(entity => (
                world.Store<Position>().Get(entity).Value, world.Store<Rotation>().Get(entity).Value, world.Store<Scale>().Get(entity).Value)),
        ];
    }

    private static void AssertSame((Vector3 Position, Quaternion Rotation, Vector3 Scale) expected,
        (Vector3 Position, Quaternion Rotation, Vector3 Scale) actual)
    {
        Assert.True(Vector3.Distance(expected.Position, actual.Position) < 1e-3f, $"{expected.Position} != {actual.Position}");
        Assert.True(MathF.Abs(Quaternion.Dot(expected.Rotation, actual.Rotation)) > 0.9999f, $"{expected.Rotation} != {actual.Rotation}");
        Assert.True(Vector3.Distance(expected.Scale, actual.Scale) < 1e-3f, $"{expected.Scale} != {actual.Scale}");
    }

    [Fact]
    public void Contained_prefabs_are_where_they_would_be_spawned_on_their_own()
    {
        var inner = new PrefabData(
        [
            new(-1, At(new Vector3(1, 2, 3), Turned)), new(0, At(new Vector3(0, 1, 0), Turned, new Vector3(2))),
            new(1, At(new Vector3(3, 0, 1))), new(-1, At(new Vector3(-4, 0, 0))),
        ]);
        Vector3 at = new(5, 0, -2), scale = new(1, 2, 3), below = new(0, 0, 7);
        var flat = PrefabNesting.Flatten(
        [
            new(-1, At(new Vector3(10, 0, 0), Turned)), new(0, At(at, Turned, scale), inner), new(1, At(below, Turned)),
        ]);

        var places = Places(flat, Vector3.Zero, Quaternion.Identity);
        var origin = new Vector3(10, 0, 0) + Vector3.Transform(at, Turned);
        var expected = Places(inner, origin, Turned * Turned, scale);
        Assert.Equal(1 + expected.Length + 1, places.Length);
        for (var i = 0; i < expected.Length; i++) AssertSame(expected[i], places[1 + i]);
        // What is below it is relative to where the prefab was put, not to the prefab's first entity.
        AssertSame((origin + Vector3.Transform(below, Turned * Turned), Turned * Turned * Turned, Vector3.One), places[^1]);
        Assert.Equal(1, flat.Entities[^1].Parent);
    }

    [Fact]
    public void Components_of_the_part_replace_those_of_the_first_entity()
    {
        var inner = new PrefabData(
        [
            new(-1, [PrefabComponent.Of(new Health { Current = 1, Max = 1 }), PrefabComponent.Of(new Velocity { Resting = true })]),
            new(0, [PrefabComponent.Of(new Health { Current = 2, Max = 2 })]),
        ]);
        var flat = PrefabNesting.Flatten([new(-1, [PrefabComponent.Of(new Health { Current = 9, Max = 9 })], inner)]);

        var world = new EcsWorld(EcsSide.Server);
        var entities = PrefabSpawner.Spawn(world, flat, Vector3.Zero, Quaternion.Identity);
        Assert.Equal([9, 2], entities.Select(entity => (i32)world.Store<Health>().Get(entity).Max));
        Assert.True(world.Store<Velocity>().Get(entities[0]).Resting);
    }

    [Fact]
    public void Without_nesting_nothing_changes()
    {
        PrefabPart[] parts = [new(-1, []), new(0, At(Vector3.One))];
        var flat = PrefabNesting.Flatten(parts);
        Assert.Equal(parts.Select(part => (part.Parent, part.Components)), flat.Entities.Select(entity => (entity.Parent, entity.Components)));
        Assert.Throws<InvalidDataException>(() => PrefabNesting.Flatten([new(0, [])]));
    }
}
