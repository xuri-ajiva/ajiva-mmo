using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using Engine.Interception;

namespace Engine.Common.Core.Ecs;

public enum EcsSide : u8
{
    Server,
    Client,
}

/// <summary>
/// Entities and their components. A world has a store for every registered component type that exists on its side,
/// created on first use, so deleting an entity, clearing the world and setting a component by type id always cover all
/// of them, also types that were registered after the world was created.
/// </summary>
/// <remarks>
/// Derived worlds name the stores their systems use as properties (<see cref="Dense{T}"/> and friends); that only saves
/// the lookup. Not thread safe: whoever owns the world decides how access is serialized.
/// </remarks>
[ExcludeFromInterception]
public class EcsWorld(EcsSide side)
{
    /// <summary>Per entity index: odd while an entity lives there, even while it is free.</summary>
    private u32[] _generations = [];
    private readonly EntitySlots _slots = new();

    /// <summary>By <see cref="ComponentType.Index"/>; null where this world has not used the type yet.</summary>
    private ComponentStore?[] _stores = [];

    /// <summary>The non-null <see cref="_stores"/>; replaced, never changed, so adding a store can't break a loop over it.</summary>
    private ComponentStore[] _used = [];

    private PagePass? _pass;

    public EcsSide Side { get; } = side;

    public i32 EntityCount { get; private set; }

    /// <summary>Stamped on every change to a synced component; see <see cref="CloseVersion"/>.</summary>
    public u32 Version { get; private set; } = 1;

    /// <summary>
    /// Starts a new version and returns the one that ended. A consumer that has handled everything up to the returned
    /// version finds later changes with <c>ChangedSince(returned)</c>.
    /// </summary>
    public u32 CloseVersion() => Version++;

    /// <summary>The stores in use.</summary>
    public ReadOnlySpan<ComponentStore> Stores => _used;

    /// <param name="group">Which entities it should be stored next to, if they are often handled together.</param>
    public EntityId CreateEntity(EntityGroup group = default)
    {
        RequireNoPass();
        var index = _slots.Allocate(group);
        if (index >= _generations.Length)
            Array.Resize(ref _generations, i32.Max(_slots.End, _generations.Length * 2));
        EntityCount++;
        return new EntityId(index, ++_generations[index]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsAlive(EntityId id)
    {
        var generations = _generations;
        return (u32)id.Index < (u32)generations.Length && generations[id.Index] == id.Generation &&
               (id.Generation & 1) != 0;
    }

    /// <summary>The entity that lives at <paramref name="index"/> now, or <see cref="EntityId.Invalid"/>; for tools.</summary>
    public EntityId FindAt(i32 index) =>
        index >= 0 && index < _generations.Length && (_generations[index] & 1) != 0 ? IdAt(index) : EntityId.Invalid;

    /// <summary>Every living entity, whatever components it has; for tools.</summary>
    public IEnumerable<EntityId> AllEntities()
    {
        for (var index = 0; index < _generations.Length; index++)
            if ((_generations[index] & 1) != 0)
                yield return IdAt(index);
    }

    internal EntityId IdAt(i32 index) => new(index, _generations[index]);

    /// <summary>
    /// The <see cref="PhysicsBody"/> bodies of entities deleted since <see cref="EcsPhysics"/> last looked; it destroys
    /// them and clears the list.
    /// </summary>
    public List<Engine.Common.Physics.BodyId> DeletedBodies { get; } = [];

    /// <summary>Removes the entity with all its components.</summary>
    /// <returns>False if it doesn't exist (any more).</returns>
    public virtual bool DeleteEntity(EntityId id)
    {
        if (!IsAlive(id)) return false;
        RequireNoPass();
        if (FindStore(ComponentTypes.Get<PhysicsBody>()) is ComponentStore<PhysicsBody> bodies &&
            bodies.TryGet(id, out var body))
            DeletedBodies.Add(body.Body);
        foreach (var store in _used)
        {
            if (store.HasSlot(id.Index)) store.RemoveSlot(id.Index);
        }

        Release(id.Index);
        return true;
    }

    /// <summary>Deletes every entity. Ids handed out before stay invalid.</summary>
    public virtual void ClearAllEntities()
    {
        RequireNoPass();
        if (FindStore(ComponentTypes.Get<PhysicsBody>()) is SparseStore<PhysicsBody> bodies)
            foreach (var link in bodies.Values) DeletedBodies.Add(link.Body);
        foreach (var store in _used) store.Clear();
        for (var index = 0; index < _generations.Length; index++)
        {
            if ((_generations[index] & 1) != 0) Release(index);
        }
    }

    private void Release(i32 index)
    {
        _generations[index]++;
        _slots.Release(index);
        EntityCount--;
    }

    /// <summary>Pages of a pass run on several threads, so only their own values may change until it is over.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RequireNoPass()
    {
        if (_pass is { IsRunning: true }) ThrowInPass();
    }

    [DoesNotReturn]
    private static void ThrowInPass() => throw new InvalidOperationException(
        $"The world can't change while {nameof(EntityQuery.ForEachPage)} runs. Change values through the page and the " +
        $"rest with {nameof(EntityPage)}.{nameof(EntityPage.Later)}.");

    internal void RunPages(EntityQuery query, PageJob job, bool parallel) =>
        (_pass ??= new PagePass(this)).Run(query, job, parallel);

    public ComponentStore<T> Store<T>() where T : struct, IEcsComponent<T> =>
        (ComponentStore<T>)Store(ComponentTypes.Get<T>());

    /// <exception cref="InvalidOperationException">The component doesn't exist on this world's side.</exception>
    public ComponentStore Store(ComponentType type) => FindStore(type) ?? AddStore(type);

    /// <summary>The type's store if this world has one, which it doesn't until something uses it.</summary>
    public ComponentStore? FindStore(ComponentType type) => type.Index < _stores.Length ? _stores[type.Index] : null;

    /// <summary>
    /// Removes the component from every entity and forgets its store, before the assembly that defines it is unloaded.
    /// </summary>
    public void DropStore(ComponentType type)
    {
        if (FindStore(type) is not { } store) return;
        RequireNoPass();
        _stores[type.Index] = null;
        _used = [.. _used.Where(used => used != store)];
    }

    private ComponentStore AddStore(ComponentType type)
    {
        if (!type.ExistsOn(Side))
            throw new InvalidOperationException($"{type.Name} is a {type.Scope} component; this is a {Side} world.");
        RequireNoPass();
        if (type.Index >= _stores.Length) Array.Resize(ref _stores, i32.Max(type.Index + 1, ComponentTypes.All.Count));
        var store = _stores[type.Index] = type.CreateStore(this);
        _used = [.. _used, store];
        return store;
    }

    /// <summary>The store of a component declared as <see cref="ComponentStorage.Dense"/>.</summary>
    protected DenseStore<T> Dense<T>() where T : struct, IEcsComponent<T> => As<DenseStore<T>, T>();

    /// <summary>The store of a component declared as <see cref="ComponentStorage.Sparse"/>, the default.</summary>
    protected SparseStore<T> Sparse<T>() where T : struct, IEcsComponent<T> => As<SparseStore<T>, T>();

    /// <summary>The store of a component without fields.</summary>
    protected TagStore<T> Tag<T>() where T : struct, IEcsComponent<T> => As<TagStore<T>, T>();

    private TStore As<TStore, T>() where TStore : ComponentStore<T> where T : struct, IEcsComponent<T> =>
        Store<T>() as TStore ?? throw new InvalidOperationException(
            $"{typeof(T).Name} is declared with {ComponentTypes.Get<T>().Storage} storage.");

    /// <summary>
    /// The entities that have all the given components. Deleting the current entity or changing its components while
    /// iterating is fine; other entities whose components change may or may not still show up.
    /// </summary>
    public EntityQuery Query(ComponentStore first, ComponentStore? second = null, ComponentStore? third = null,
        ComponentStore? fourth = null) => new(this, first, second, third, fourth, null);
}

/// <summary>Intersects presence bits, 64 entities at a time. See <see cref="EcsWorld.Query"/>.</summary>
[ExcludeFromInterception]
public readonly struct EntityQuery(EcsWorld world, ComponentStore first, ComponentStore? second,
    ComponentStore? third, ComponentStore? fourth, ComponentStore? without)
{
    private readonly EcsWorld _world = world;
    private readonly ComponentStore _first = first;
    private readonly ComponentStore? _second = second, _third = third, _fourth = fourth, _without = without;

    /// <summary>Leaves out the entities that have <paramref name="excluded"/> too.</summary>
    public EntityQuery Without(ComponentStore excluded) => _without is null
        ? new EntityQuery(_world, _first, _second, _third, _fourth, excluded)
        : throw new NotSupportedException("A query can leave out one component.");

    public Enumerator GetEnumerator() => new(this);

    /// <summary>
    /// Runs <paramref name="job"/> once for every page that has matching entities, on several threads, and returns when
    /// all are done. Much faster than visiting entities one by one when a system does the same to all of them.
    /// </summary>
    /// <remarks>
    /// The job may change the values of its own page and must report them with
    /// <see cref="EntityPage.MarkChanged(ComponentStore)"/>. It may read components of other entities only if no page
    /// writes that component. Everything else (creating, deleting, giving or taking components) goes through
    /// <see cref="EntityPage.Later"/>; the world throws otherwise. If a job throws, the pages that ran keep their
    /// changes, nothing queued with Later happens, and exceptions from several threads arrive as an
    /// <see cref="AggregateException"/>.
    /// </remarks>
    /// <param name="job">Keep it in a field: a lambda or method group that captures something allocates every time.</param>
    /// <param name="parallel">False to run all pages on this thread, in order.</param>
    public void ForEachPage(PageJob job, bool parallel = true) => _world.RunPages(this, job, parallel);

    internal i32 Pages => _first.PageCount;

    internal u64 Word(i32 word)
    {
        var bits = _first.PresenceWord(word);
        if (_second is not null) bits &= _second.PresenceWord(word);
        if (_third is not null) bits &= _third.PresenceWord(word);
        if (_fourth is not null) bits &= _fourth.PresenceWord(word);
        if (_without is not null) bits &= ~_without.PresenceWord(word);
        return bits;
    }

    [ExcludeFromInterception]
    public ref struct Enumerator(EntityQuery query)
    {
        private readonly EntityQuery _query = query;
        private readonly i32 _words = query._first.PresenceWords;
        private i32 _word = -1;
        private i32 _index;
        private u64 _bits;

        public readonly EntityId Current => _query._world.IdAt(_index);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            while (_bits == 0)
            {
                if (++_word >= _words) return false;
                _bits = _query.Word(_word);
            }

            _index = (_word << 6) + BitOperations.TrailingZeroCount(_bits);
            _bits &= _bits - 1;
            return true;
        }
    }
}
