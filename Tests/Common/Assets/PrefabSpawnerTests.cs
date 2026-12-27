using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Tests.Common.Ecs;
using MemoryPack;
using Xunit;

namespace Tests.Common.Assets;

public sealed class PrefabSpawnerTests
{
    [Fact]
    public void Children_are_placed_relative_to_their_parent_and_components_are_applied()
    {
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
        var prefab = new PrefabData([
            new PrefabEntity(-1, [
                PrefabComponent.Of(new Velocity { Angular = Vector3.UnitZ }),
                PrefabComponent.Of(new Scale { Value = new Vector3(2) }),
            ]),
            new PrefabEntity(0, [
                PrefabComponent.Of(new Position(new Vector3(1, 0, 0))),
                PrefabComponent.Of(new Health { Current = 5, Max = 10 }),
            ]),
        ]);
        // Through the wire format, as a cooked prefab arrives.
        prefab = MemoryPackSerializer.Deserialize<PrefabData>(MemoryPackSerializer.Serialize(prefab))!;
        PrefabSpawner.Validate(prefab);

        var world = new EcsWorld(EcsSide.Server);
        var entities = PrefabSpawner.Spawn(world, prefab, new Vector3(10, 2, 0), turn);

        Assert.Equal(2, entities.Length);
        Assert.Equal(Vector3.UnitZ, world.Store<Velocity>().Get(entities[0]).Angular);
        Assert.Equal(new Vector3(10, 2, 0), world.Store<Position>().Get(entities[0]).Value);
        Assert.Equal(new Health { Current = 5, Max = 10 }, world.Store<Health>().Get(entities[1]));
        // (1, 0, 0) turned a quarter around Y is (0, 0, -1).
        var child = world.Store<Position>().Get(entities[1]).Value;
        Assert.True(Vector3.Distance(new Vector3(10, 2, -1), child) < 1e-5f, $"child at {child}");
        Assert.Equal(turn, world.Store<Rotation>().Get(entities[1]).Value);
        Assert.Equal(new Vector3(2), world.Store<Scale>().Get(entities[0]).Value);
        Assert.Equal(Vector3.One, world.Store<Scale>().Get(entities[1]).Value);
    }

    [Fact]
    public void A_scale_applies_to_distances_too_and_overrides_go_to_the_first_entity()
    {
        var prefab = new PrefabData([
            new PrefabEntity(-1, [
                PrefabComponent.Of(new Scale { Value = new Vector3(3) }),
                PrefabComponent.Of(new Health { Current = 5, Max = 10 }),
            ]),
            new PrefabEntity(0, [PrefabComponent.Of(new Position(new Vector3(1, 0, 0)))]),
        ]);
        var world = new EcsWorld(EcsSide.Server);

        var entities = PrefabSpawner.Spawn(world, prefab, new Vector3(10, 0, 0), Quaternion.Identity,
            scale: new Vector3(2), overrides: [PrefabComponent.Of(new Health { Current = 1, Max = 1 })]);

        // The first entity's own scale is not its child's.
        Assert.Equal(new Vector3(6), world.Store<Scale>().Get(entities[0]).Value);
        Assert.Equal(new Vector3(2), world.Store<Scale>().Get(entities[1]).Value);
        Assert.Equal(new Vector3(12, 0, 0), world.Store<Position>().Get(entities[1]).Value);
        Assert.Equal(1, world.Store<Health>().Get(entities[0]).Max);
        Assert.False(world.Store<Health>().Has(entities[1]));
    }

    [Fact]
    public void Components_of_the_other_side_are_skipped()
    {
        var prefab = new PrefabData([
            new PrefabEntity(-1, [PrefabComponent.Of(new ClientOnly { Value = 1 })]),
        ]);

        var type = ComponentTypes.Get<ClientOnly>();
        var server = new EcsWorld(EcsSide.Server);
        PrefabSpawner.Spawn(server, prefab, Vector3.Zero, Quaternion.Identity);
        Assert.Null(server.FindStore(type));

        var client = new EcsWorld(EcsSide.Client);
        PrefabSpawner.Spawn(client, prefab, Vector3.Zero, Quaternion.Identity);
        Assert.Equal(1, client.FindStore(type)?.Count);
    }

    public static TheoryData<PrefabData> Broken() =>
    [
        new PrefabData([]),
        new PrefabData([new PrefabEntity(0, [])]),
        new PrefabData([new PrefabEntity(-1, []), new PrefabEntity(2, []), new PrefabEntity(-1, [])]),
        new PrefabData([new PrefabEntity(-1, [new PrefabComponent(new ComponentTypeId(1), [])])]),
        new PrefabData([new PrefabEntity(-1, [new PrefabComponent(LocalReference.ComponentTypeId, [])])]),
        new PrefabData([new PrefabEntity(-1, [], AssetId.FromKey("lamp/prefab"))]),
    ];

    [Theory]
    [MemberData(nameof(Broken))]
    public void Prefabs_that_cannot_be_spawned_fail_validation(PrefabData prefab) =>
        Assert.Throws<InvalidDataException>(() => PrefabSpawner.Validate(prefab));

    [Fact]
    public void Stored_data_of_the_wrong_size_is_rejected() =>
        Assert.Throws<InvalidDataException>(() => ComponentTypes.Get<Velocity>().Read(new u8[3]));
}
