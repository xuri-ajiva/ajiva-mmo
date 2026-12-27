using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Xunit;

namespace Tests.Common.Ecs;

public sealed class ComponentStoreTests
{
    private readonly EcsWorld _world = new(EcsSide.Server);

    [Fact]
    public void A_dense_store_behaves_like_a_dictionary() =>
        CompareWithDictionary(_world.Store<DenseNumber>(), value => new DenseNumber { Value = value }, c => c.Value);

    [Fact]
    public void A_sparse_store_behaves_like_a_dictionary() =>
        CompareWithDictionary(_world.Store<SparseNumber>(), value => new SparseNumber { Value = value }, c => c.Value);

    private void CompareWithDictionary<T>(ComponentStore<T> store, Func<i32, T> create, Func<T, i32> read)
        where T : struct, IEcsComponent<T>
    {
        var random = new Random(7);
        var entities = Enumerable.Range(0, 5000).Select(_ => _world.CreateEntity()).ToArray();
        var expected = new Dictionary<EntityId, i32>();
        var changed = new HashSet<EntityId>();
        var since = 0u;
        for (var step = 0; step < 50_000; step++)
        {
            if (step == 45_000)
            {
                since = _world.CloseVersion();
                changed.Clear();
            }

            var entity = entities[random.Next(entities.Length)];
            switch (random.Next(3))
            {
                case 0:
                    store.Set(entity, create(step));
                    expected[entity] = step;
                    changed.Add(entity);
                    break;
                case 1 when expected.ContainsKey(entity):
                    store.Edit(entity) = create(-step);
                    expected[entity] = -step;
                    changed.Add(entity);
                    break;
                case 2:
                    var had = expected.Remove(entity);
                    Assert.Equal(had, store.Remove(entity));
                    if (had) changed.Add(entity);
                    break;
            }
        }

        Assert.Equal(expected.Count, store.Count);
        foreach (var entity in entities)
        {
            Assert.Equal(expected.TryGetValue(entity, out var value), store.TryGet(entity, out var component));
            if (store.Has(entity)) Assert.Equal(value, read(component));
            else Assert.Throws<InvalidOperationException>(() => store.Get(entity));
        }

        var found = new HashSet<EntityId>();
        foreach (var entity in store.ChangedSince(since)) Assert.True(found.Add(entity));
        Assert.Equal(changed, found);
    }

    [Fact]
    public void A_dense_reference_survives_other_entities_getting_the_component()
    {
        var store = _world.Store<DenseNumber>();
        var entity = _world.CreateEntity();
        store.Set(entity, default);
        ref var number = ref store.Edit(entity);
        for (var i = 0; i < 10_000; i++) store.Set(_world.CreateEntity(), default);
        number.Value = 5;

        Assert.Equal(5, store.Get(entity).Value);
    }

    [Fact]
    public void Several_consumers_see_the_same_changes_without_clearing_them()
    {
        var store = _world.Store<SparseNumber>();
        var entity = _world.CreateEntity();
        store.Set(entity, default);
        var slow = _world.CloseVersion();
        store.Edit(entity).Value = 1;
        var fast = _world.CloseVersion();

        Assert.True(store.ChangedSince(entity, slow));
        Assert.False(store.ChangedSince(entity, fast));
        store.Remove(entity);
        Assert.True(store.ChangedSince(entity, fast));
    }

    [Fact]
    public void Reading_is_not_a_change()
    {
        var store = _world.Store<DenseNumber>();
        var entity = _world.CreateEntity();
        store.Set(entity, default);
        var (revision, version) = (store.Revision, _world.CloseVersion());
        _ = store.Get(entity);
        _ = store.TryGet(entity, out _);

        Assert.Equal(revision, store.Revision);
        Assert.False(store.ChangedSince(entity, version));
    }

    [Fact]
    public void A_store_of_a_local_component_does_not_track_changes()
    {
        var store = _world.Store<LocalReference>();
        store.Set(_world.CreateEntity(), default);

        Assert.Throws<InvalidOperationException>(() => store.ChangedSince(0));
    }

    /// <summary>Prefabs cooked before Velocity got its Resting flag hold 24 bytes and must keep loading.</summary>
    [Fact]
    public void Data_stored_before_a_component_grew_still_reads()
    {
        var type = ComponentTypes.Get<Velocity>();
        var stored = type.ToData(new Velocity { Linear = new(1, 2, 3), Angular = new(4, 5, 6), Resting = true });

        Assert.Equal(new Velocity { Linear = new(1, 2, 3), Angular = new(4, 5, 6) }, type.Read(stored.AsSpan(..24)));
        Assert.True(type.Read(stored).Resting);
        Assert.Throws<InvalidDataException>(() => type.Read(stored.AsSpan(..20)));
    }

    [Fact]
    public void A_prefab_without_shadows_only_differs_in_that()
    {
        var health = PrefabComponent.Of(new Health { Current = 1, Max = 2 });
        var look = new Renderable { Mesh = new(1), Material = new(2) };
        var prefab = new PrefabData([new(-1, [health]), new(0, [PrefabComponent.Of(look), health])]).WithoutShadows();

        Assert.Equal([health], prefab.Entities[0].Components);
        Assert.Equal((0, health), (prefab.Entities[1].Parent, prefab.Entities[1].Components[1]));
        Assert.Equal(look with { Shadows = ShadowCasting.Off },
            ComponentTypes.Get<Renderable>().Read(prefab.Entities[1].Components[0].Data));
    }
}
