using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using Engine.Interception;

namespace Engine.Common.Core.Ecs;

/// <summary>
/// The values of one component type in one world. This base knows which entities have the component and, for synced
/// components, the <see cref="EcsWorld.Version"/> of each entity's last change; the subclasses decide where values live.
/// </summary>
/// <remarks>
/// Not thread safe, like the world it belongs to. Changes are versions rather than dirty flags, so any number of
/// consumers can ask "what changed since I last looked" without clearing anything for the others.
/// </remarks>
[ExcludeFromInterception]
public abstract class ComponentStore
{
    internal const i32 PageShift = 10;
    internal const i32 PageSize = 1 << PageShift;
    internal const i32 PageMask = PageSize - 1;

    private u64[] _present = [];

    /// <summary>Per entity slot, the version of its last change or removal; pages exist where something changed.</summary>
    private u32[]?[] _changed = [];
    private u32[] _pageChanged = [];
    private readonly bool _tracked;

    /// <summary>Set by any thread of a page pass, and turned into the store-wide numbers when it ends.</summary>
    private volatile bool _changedInPass;

    private protected ComponentStore(EcsWorld world, ComponentType type)
    {
        World = world;
        Type = type;
        _tracked = type.Sync != ComponentSync.None;
    }

    public EcsWorld World { get; }
    public ComponentType Type { get; }

    /// <summary>How many entities have the component.</summary>
    public i32 Count { get; private set; }

    /// <summary>Goes up with every change to the store, also within one world version. For caches built from it.</summary>
    public u64 Revision { get; private set; }

    /// <summary>The world version of the last change to any entity's component; 0 if this store tracks no changes.</summary>
    public u32 LastChanged { get; private set; }

    /// <summary>False for an entity that no longer exists.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(EntityId id) => World.IsAlive(id) && HasSlot(id.Index);

    /// <summary>Whether the component was set, edited or removed after <paramref name="version"/>.</summary>
    public bool ChangedSince(EntityId id, u32 version) => World.IsAlive(id) && SlotVersion(id.Index) > version;

    /// <summary>
    /// The entities whose component was set, edited or removed after <paramref name="version"/>; the removed ones no
    /// longer have it. Deleted entities are not listed.
    /// </summary>
    public ChangedEntities ChangedSince(u32 version)
    {
        if (!_tracked)
            throw new InvalidOperationException($"{Type.Name} is not synced, so its store doesn't track changes.");
        return new ChangedEntities(this, version);
    }

    /// <returns>False if the entity didn't have the component.</returns>
    public bool Remove(EntityId id)
    {
        if (!Has(id)) return false;
        RemoveSlot(id.Index);
        return true;
    }

    internal void RemoveSlot(i32 index)
    {
        World.RequireNoPass();
        ReleaseSlot(index);
        _present[index >> 6] &= ~(1UL << index);
        Count--;
        MarkChanged(index);
    }

    internal virtual void Clear()
    {
        Array.Clear(_present);
        Array.Clear(_changed);
        Array.Clear(_pageChanged);
        LastChanged = 0;
        Count = 0;
        Revision++;
    }

    /// <summary>64 entities' presence bits; <paramref name="word"/> is the entity index divided by 64.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal u64 PresenceWord(i32 word)
    {
        var present = _present;
        return (u32)word < (u32)present.Length ? present[word] : 0;
    }

    internal i32 PresenceWords => _present.Length;

    /// <summary>Upper bound for <see cref="EntityPage.Index"/> in queries that start with this store.</summary>
    public i32 PageCount => (PresenceWords + EntityPage.Words - 1) / EntityPage.Words;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool HasSlot(i32 index) => (PresenceWord(index >> 6) >> index & 1) != 0;

    internal u32 SlotVersion(i32 index)
    {
        var page = index >> PageShift;
        return page < _changed.Length && _changed[page] is { } versions ? versions[index & PageMask] : 0;
    }

    /// <summary>Frees the value of a slot that is about to lose the component.</summary>
    private protected abstract void ReleaseSlot(i32 index);

    private protected void AddSlot(i32 index)
    {
        var word = index >> 6;
        if (word >= _present.Length) Array.Resize(ref _present, i32.Max(word + 1, _present.Length * 2));
        _present[word] |= 1UL << index;
        Count++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected void MarkChanged(i32 index)
    {
        World.RequireNoPass();
        Revision++;
        if (!_tracked) return;
        var version = World.Version;
        var page = index >> PageShift;
        var changed = _changed;
        if (page >= changed.Length || changed[page] is not { } versions) versions = AddChangePage(page);
        versions[index & PageMask] = version;
        _pageChanged[page] = version;
        LastChanged = version;
    }

    /// <summary><see cref="MarkChanged"/> for entities of one page that all have the component. Safe from page jobs.</summary>
    internal void MarkPageChanged(i32 page, i32 word, u64 entities)
    {
        _changedInPass = true;
        if (!_tracked) return;
        var version = World.Version;
        var versions = _changed[page].AsSpan(word * 64, 64);
        if (entities == ~0UL)
        {
            versions.Fill(version);
        }
        else
        {
            for (var lane = 0; lane < 64; lane += Vector<u32>.Count)
            {
                var at = versions[lane..];
                Vector.ConditionalSelect(Vector.AsVectorUInt32(Lanes.Mask(entities, lane)), new Vector<u32>(version),
                    new Vector<u32>(at)).CopyTo(at);
            }
        }

        _pageChanged[page] = version;
    }

    /// <summary>The slots of 64 in a page that changed after <paramref name="version"/>.</summary>
    internal u64 PageChangedSince(i32 page, i32 word, u32 version)
    {
        if (page >= _pageChanged.Length || _pageChanged[page] <= version) return 0;
        var versions = _changed[page].AsSpan(word * 64, 64);
        var changed = 0UL;
        for (var lane = 0; lane < 64; lane += Vector<u32>.Count)
        {
            var later = Vector.GreaterThan(new Vector<u32>(versions[lane..]), new Vector<u32>(version));
            changed |= Lanes.Bits(Vector.AsVectorInt32(later), lane);
        }

        return changed;
    }

    internal void EndPass()
    {
        if (!_changedInPass) return;
        _changedInPass = false;
        Revision++;
        if (_tracked) LastChanged = World.Version;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private u32[] AddChangePage(i32 page)
    {
        if (page >= _changed.Length)
        {
            var pages = i32.Max(page + 1, _changed.Length * 2);
            Array.Resize(ref _pageChanged, pages);
            Array.Resize(ref _changed, pages);
        }

        return _changed[page] = new u32[PageSize];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected void Require(EntityId id)
    {
        if (!Has(id)) ThrowMissing(id);
    }

    [DoesNotReturn]
    private void ThrowMissing(EntityId id) => throw new InvalidOperationException(World.IsAlive(id)
        ? $"{id} has no {Type.Name}."
        : $"{id} doesn't exist (any more), so it has no {Type.Name}.");

    [ExcludeFromInterception]
    public ref struct ChangedEntities(ComponentStore store, u32 version)
    {
        private i32 _index = -1;

        public ChangedEntities GetEnumerator() => this;
        public EntityId Current => store.World.IdAt(_index);

        public bool MoveNext()
        {
            while (++_index < store._pageChanged.Length << PageShift)
            {
                // A page without any change has version 0 and no versions array, so it never gets past this.
                if ((_index & PageMask) == 0 && store._pageChanged[_index >> PageShift] <= version)
                {
                    _index += PageMask;
                    continue;
                }

                if (store._changed[_index >> PageShift]![_index & PageMask] > version &&
                    store.World.IsAlive(store.World.IdAt(_index)))
                    return true;
            }

            return false;
        }
    }
}

/// <inheritdoc/>
[ExcludeFromInterception]
public abstract class ComponentStore<T> : ComponentStore where T : struct, IEcsComponent<T>
{
    private protected ComponentStore(EcsWorld world, ComponentType type) : base(world, type)
    {
    }

    /// <summary>Reads the component. The reference is valid until the entity loses it; see the store for more.</summary>
    /// <exception cref="InvalidOperationException">The entity doesn't have the component.</exception>
    public abstract ref readonly T Get(EntityId id);

    /// <summary>The component for writing; counts as a change, so use <see cref="Get"/> to only look.</summary>
    /// <inheritdoc cref="Get"/>
    public abstract ref T Edit(EntityId id);

    /// <summary>
    /// The component for writing without counting as a change: no change version moves, so neither the grid, nor
    /// clients, nor systems that look for changes hear of it. For values others work out themselves, such as a pose
    /// physics moved; <see cref="MarkChanged(EntityId)"/> once they can't.
    /// </summary>
    /// <inheritdoc cref="Get"/>
    public ref T EditQuietly(EntityId id)
    {
        Require(id);
        return ref Slot(id.Index);
    }

    /// <summary>Counts the component as changed now, as an <see cref="Edit"/> would, without writing it.</summary>
    /// <inheritdoc cref="Get"/>
    public void MarkChanged(EntityId id)
    {
        Require(id);
        MarkChanged(id.Index);
    }

    /// <summary>Gives the entity the component, or replaces the one it has.</summary>
    /// <exception cref="InvalidOperationException">The entity doesn't exist.</exception>
    public void Set(EntityId id, in T component)
    {
        if (!World.IsAlive(id))
            throw new InvalidOperationException($"{id} doesn't exist (any more); can't set its {Type.Name}.");
        World.RequireNoPass();
        if (!HasSlot(id.Index))
        {
            ReserveSlot(id.Index);
            AddSlot(id.Index);
        }

        Slot(id.Index) = component;
        MarkChanged(id.Index);
    }

    public bool TryGet(EntityId id, out T component)
    {
        if (Has(id))
        {
            component = Slot(id.Index);
            return true;
        }

        component = default;
        return false;
    }

    /// <summary>The value of a slot that has the component; doesn't check and doesn't count as a change.</summary>
    internal abstract ref T Slot(i32 index);

    /// <summary>Makes room for the value of a slot that doesn't have the component yet.</summary>
    private protected abstract void ReserveSlot(i32 index);
}

/// <summary>
/// One slot per entity, in pages that exist where an entity has the component. Lookup is two array reads, and a
/// reference stays valid while the entity keeps the component, also when other entities get or lose theirs.
/// </summary>
[ExcludeFromInterception]
public sealed class DenseStore<T> : ComponentStore<T> where T : struct, IEcsComponent<T>
{
    private T[]?[] _pages = [];

    internal DenseStore(EcsWorld world, ComponentType type) : base(world, type)
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override ref readonly T Get(EntityId id)
    {
        Require(id);
        return ref Slot(id.Index);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override ref T Edit(EntityId id)
    {
        Require(id);
        MarkChanged(id.Index);
        return ref Slot(id.Index);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal override ref T Slot(i32 index) => ref _pages[index >> PageShift]![index & PageMask];

    internal Span<T> Page(i32 page) => page < _pages.Length && _pages[page] is { } values
        ? values
        : throw new InvalidOperationException($"No entity of this page has {Type.Name}; was its store in the query?");

    internal override void Clear()
    {
        base.Clear();
        _pages = [];
    }

    private protected override void ReserveSlot(i32 index)
    {
        var page = index >> PageShift;
        if (page >= _pages.Length) Array.Resize(ref _pages, i32.Max(page + 1, _pages.Length * 2));
        _pages[page] ??= new T[PageSize];
    }

    private protected override void ReleaseSlot(i32 index) => Slot(index) = default;
}

/// <summary>
/// Values packed together, found through an index. Setting or removing any entity's component can move the others, so a
/// reference is only valid until then.
/// </summary>
[ExcludeFromInterception]
public sealed class SparseStore<T> : ComponentStore<T> where T : struct, IEcsComponent<T>
{
    private const i32 InitialCapacity = 16;

    private T[] _values = [];

    /// <summary>The entity index each packed value belongs to.</summary>
    private i32[] _owners = [];
    private i32 _used;

    /// <summary>Entity index to position in <see cref="_values"/>; only meaningful where the component is present.</summary>
    private i32[]?[] _positions = [];

    internal SparseStore(EcsWorld world, ComponentType type) : base(world, type)
    {
    }

    /// <summary>All values, in no particular order.</summary>
    public ReadOnlySpan<T> Values => _values.AsSpan(0, _used);

    /// <summary>Entity slot index for each packed entry in <see cref="Values"/>.</summary>
    public ReadOnlySpan<i32> Owners => _owners.AsSpan(0, _used);

    public override ref readonly T Get(EntityId id)
    {
        Require(id);
        return ref Slot(id.Index);
    }

    public override ref T Edit(EntityId id)
    {
        Require(id);
        MarkChanged(id.Index);
        return ref Slot(id.Index);
    }

    internal override ref T Slot(i32 index) => ref _values[Position(index)];

    internal override void Clear()
    {
        base.Clear();
        _values = [];
        _owners = [];
        _positions = [];
        _used = 0;
    }

    private ref i32 Position(i32 index) => ref _positions[index >> PageShift]![index & PageMask];

    private protected override void ReserveSlot(i32 index)
    {
        var page = index >> PageShift;
        if (page >= _positions.Length) Array.Resize(ref _positions, i32.Max(page + 1, _positions.Length * 2));
        _positions[page] ??= new i32[PageSize];
        if (_used == _values.Length)
        {
            var capacity = i32.Max(InitialCapacity, _used * 2);
            Array.Resize(ref _values, capacity);
            Array.Resize(ref _owners, capacity);
        }

        _owners[_used] = index;
        Position(index) = _used++;
    }

    private protected override void ReleaseSlot(i32 index)
    {
        var position = Position(index);
        var last = --_used;
        _values[position] = _values[last];
        _owners[position] = _owners[last];
        Position(_owners[position]) = position;
        _values[last] = default;
    }
}

/// <summary>Only remembers who has the component; every entity's value is the same empty struct.</summary>
[ExcludeFromInterception]
public sealed class TagStore<T> : ComponentStore<T> where T : struct, IEcsComponent<T>
{
    private T _value;

    internal TagStore(EcsWorld world, ComponentType type) : base(world, type)
    {
    }

    /// <summary>Gives the entity the tag, or takes it away.</summary>
    public void Set(EntityId id, bool tagged)
    {
        if (tagged == Has(id)) return;
        if (tagged) Set(id, default(T));
        else Remove(id);
    }

    public override ref readonly T Get(EntityId id)
    {
        Require(id);
        return ref _value;
    }

    public override ref T Edit(EntityId id)
    {
        Require(id);
        MarkChanged(id.Index);
        return ref _value;
    }

    internal override ref T Slot(i32 index) => ref _value;

    private protected override void ReserveSlot(i32 index)
    {
    }

    private protected override void ReleaseSlot(i32 index)
    {
    }
}
