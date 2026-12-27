using System.Numerics;
using Engine.Common.Core.Ecs;
using Xunit;

namespace Tests.Common.Ecs;

public sealed class EcsWorldTests
{
    private readonly EcsWorld _world = new(EcsSide.Server);

    [Fact]
    public void An_id_does_not_outlive_its_entity_when_the_index_is_reused()
    {
        var first = _world.CreateEntity();
        _world.Store<Health>().Set(first, new Health { Current = 1 });
        Assert.True(_world.DeleteEntity(first));
        var second = _world.CreateEntity();

        Assert.Equal(first.Index, second.Index);
        Assert.NotEqual(first, second);
        Assert.False(_world.IsAlive(first));
        Assert.False(_world.Store<Health>().Has(second));
        _world.Store<Health>().Set(second, new Health { Current = 2 });
        Assert.False(_world.Store<Health>().TryGet(first, out _));
        Assert.Throws<InvalidOperationException>(() => _world.Store<Health>().Set(first, default));
        Assert.False(_world.DeleteEntity(first));
        Assert.Equal(1, _world.EntityCount);
    }

    [Fact]
    public void The_default_id_is_never_alive()
    {
        Assert.False(_world.IsAlive(EntityId.Invalid));
        Assert.NotEqual(0, _world.CreateEntity().Index);
        Assert.False(_world.IsAlive(EntityId.Invalid));
        Assert.False(_world.IsAlive(new EntityId(-1, 1)));
        Assert.False(_world.IsAlive(new EntityId(i32.MaxValue, 1)));
    }

    [Fact]
    public void Deleting_an_entity_takes_every_component_with_it()
    {
        var entity = _world.CreateEntity();
        _world.Store<Position>().Set(entity, new Position(Vector3.One));
        _world.Store<Health>().Set(entity, new Health());
        _world.Store<Frozen>().Set(entity, new Frozen());
        _world.DeleteEntity(entity);

        foreach (var store in _world.Stores) Assert.Equal(0, store.Count);
    }

    [Fact]
    public void Clearing_the_world_ends_all_ids()
    {
        EntityId[] entities = [_world.CreateEntity(), _world.CreateEntity()];
        _world.DeleteEntity(entities[0]);
        _world.Store<Health>().Set(entities[1], new Health());
        _world.ClearAllEntities();

        Assert.Equal(0, _world.EntityCount);
        Assert.Equal(0, _world.Store<Health>().Count);
        EntityId[] next = [_world.CreateEntity(), _world.CreateEntity()];
        Assert.Empty(next.Intersect(entities));
        Assert.All(entities, entity => Assert.False(_world.IsAlive(entity)));
        Assert.All(next, entity => Assert.True(_world.IsAlive(entity)));
    }

    [Fact]
    public void A_query_finds_the_entities_with_all_components()
    {
        var expected = new List<EntityId>();
        for (var i = 0; i < 3000; i++)
        {
            var entity = _world.CreateEntity();
            if (i % 2 == 0) _world.Store<Position>().Set(entity, default);
            if (i % 3 == 0) _world.Store<Health>().Set(entity, default);
            if (i % 5 == 0) _world.Store<Frozen>().Set(entity, default);
            if (i % 2 == 0 && i % 3 == 0 && i % 5 != 0) expected.Add(entity);
        }

        var found = new List<EntityId>();
        foreach (var entity in _world.Query(_world.Store<Position>(), _world.Store<Health>())
                     .Without(_world.Store<Frozen>()))
            found.Add(entity);
        Assert.Equal(expected, found);
    }

    [Fact]
    public void Entities_can_be_deleted_while_a_query_visits_them()
    {
        for (var i = 0; i < 200; i++) _world.Store<Health>().Set(_world.CreateEntity(), default);

        var visited = 0;
        foreach (var entity in _world.Query(_world.Store<Health>()))
        {
            visited++;
            Assert.True(_world.DeleteEntity(entity));
        }

        Assert.Equal(200, visited);
        Assert.Equal(0, _world.EntityCount);
    }

    [Fact]
    public void A_world_has_no_components_of_the_other_side() =>
        Assert.Throws<InvalidOperationException>(() => _world.Store<ClientOnly>());

    [Fact]
    public void Types_are_found_by_id_and_by_name()
    {
        // FNV-1a 32 of "Engine.Common.Core.Ecs.Position"; cooked prefabs depend on this staying the same.
        Assert.Equal(new ComponentTypeId(0xee9bd5ad), Position.ComponentTypeId);
        Assert.Same(ComponentTypes.Get<Position>(), ComponentTypes.Find(Position.ComponentTypeId));
        Assert.Same(ComponentTypes.Get<Position>(), ComponentTypes.Find("position"));
        Assert.Same(ComponentTypes.Get<Position>(), ComponentTypes.Find("Engine.Common.Core.Ecs.Position"));
        Assert.Null(ComponentTypes.Find("Nothing"));
    }
}
