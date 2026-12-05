using System.Numerics;
using Common.Assets;
using Common.Ecs;
using MemoryPack;
using Xunit;

namespace Common.Tests.Assets;

public sealed class PrefabSpawnerTests
{
    private sealed class RecordingWorld : IGameWorld
    {
        private i32 _next = 1;
        public readonly Dictionary<EntityId, List<IComponent>> Entities = [];

        public EntityId CreateEntity()
        {
            var id = new EntityId(_next++);
            Entities[id] = [];
            return id;
        }

        public void SetComponent<T>(EntityId id, T component) where T : struct, IComponent =>
            Entities[id].Add(component);

        public T Get<T>(EntityId id) where T : struct, IComponent => Entities[id].OfType<T>().Single();
    }

    [Fact]
    public void Type_ids_are_the_hash_of_the_full_name()
    {
        // FNV-1a 32 of "Common.Ecs.Position"; cooked prefabs depend on this staying the same.
        Assert.Equal(new ComponentTypeId(0x11926750), Position.ComponentTypeId);
        Assert.Equal(ComponentTypes.All.Count, ComponentTypes.All.Select(type => type.Id).Distinct().Count());
        Assert.Equal(typeof(Velocity), ComponentTypes.Find(Velocity.ComponentTypeId)?.ClrType);
    }

    [Fact]
    public void Components_with_references_that_are_not_MemoryPackable_cannot_be_stored()
    {
        var netState = ComponentTypes.Find(NetState.ComponentTypeId);
        Assert.NotNull(netState);
        Assert.Null(netState.Serialize);
        Assert.Null(netState.Apply);
    }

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

        var world = new RecordingWorld();
        var entities = PrefabSpawner.Spawn(world, prefab, new Vector3(10, 2, 0), turn, EcsSide.Server);

        Assert.Equal(2, entities.Length);
        Assert.Equal(Vector3.UnitZ, world.Get<Velocity>(entities[0]).Angular);
        Assert.Equal(new Vector3(10, 2, 0), world.Get<Position>(entities[0]).Value);
        Assert.Equal(new Health { Current = 5, Max = 10 }, world.Get<Health>(entities[1]));
        // (1, 0, 0) turned a quarter around Y is (0, 0, -1).
        var child = world.Get<Position>(entities[1]).Value;
        Assert.True(Vector3.Distance(new Vector3(10, 2, -1), child) < 1e-5f, $"child at {child}");
        Assert.Equal(turn, world.Get<Rotation>(entities[1]).Value);
        Assert.Equal(new Vector3(2), world.Get<Scale>(entities[0]).Value);
        Assert.Equal(Vector3.One, world.Get<Scale>(entities[1]).Value);
    }

    [Fact]
    public void Components_of_the_other_side_are_skipped()
    {
        var prefab = new PrefabData([
            new PrefabEntity(-1, [PrefabComponent.Of(new PredictedPosition { Confidence = 1 })]),
        ]);

        var world = new RecordingWorld();
        var entity = PrefabSpawner.Spawn(world, prefab, Vector3.Zero, Quaternion.Identity, EcsSide.Server).Single();

        Assert.Empty(world.Entities[entity].OfType<PredictedPosition>());
    }

    public static TheoryData<PrefabData> Broken() =>
    [
        new PrefabData([]),
        new PrefabData([new PrefabEntity(0, [])]),
        new PrefabData([new PrefabEntity(-1, []), new PrefabEntity(2, []), new PrefabEntity(-1, [])]),
        new PrefabData([new PrefabEntity(-1, [new PrefabComponent(new ComponentTypeId(1), [])])]),
        new PrefabData([new PrefabEntity(-1, [new PrefabComponent(NetState.ComponentTypeId, [])])]),
    ];

    [Theory]
    [MemberData(nameof(Broken))]
    public void Prefabs_that_cannot_be_spawned_fail_validation(PrefabData prefab) =>
        Assert.Throws<InvalidDataException>(() => PrefabSpawner.Validate(prefab));

    [Fact]
    public void Stored_data_of_the_wrong_size_is_rejected() =>
        Assert.Throws<InvalidDataException>(() => ComponentSerializer.Read<Velocity>(new u8[3]));
}
