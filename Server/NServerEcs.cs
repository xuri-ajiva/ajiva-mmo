using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Common;
using Common.Ecs;
using Common.Physics;
using Common.SpacialPartitioning;
using Common.Systems;
using Interception;
using Server.Common.Core;

namespace Server;

/// <summary>A worker's world. Everything touches it under the world lock (<see cref="DoLocked"/>).</summary>
public class NServerEcs : EcsWorld
{
    /// <summary>Fewer entities changing chunk than this are not worth waking other threads for.</summary>
    private const i32 MinParallelMoves = 256;

    private static readonly i32 Shards = LoopThreads.Shared.Width;

    private readonly ServerMetrics _metrics;
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly PageJob _findMoved;
    private readonly Action<i32> _moveShard;

    /// <summary>Per page, the entities that left their chunk; kept between ticks to reuse the lists.</summary>
    private List<Move>[] _moved = [];

    /// <summary>The newest version whose changes are in the <see cref="Grid"/>.</summary>
    private u32 _gridVersion;

    public NServerEcs(ServerMetrics metrics) : base(EcsSide.Server)
    {
        _metrics = metrics;
        _findMoved = FindMoved;
        _moveShard = shard => MoveShard(shard, Shards);
        Position = Dense<Position>();
        Rotation = Dense<Rotation>();
        Scale = Dense<Scale>();
        Velocity = Dense<Velocity>();
        Renderable = Dense<Renderable>();
        Spacial = Dense<SpacialData>();
        EntityOwnership = Dense<EntityOwnership>();
        RigidBody = Sparse<RigidBody>();
        PhysicsBody = Sparse<PhysicsBody>();
    }

    public DenseStore<Position> Position { get; }
    public DenseStore<Rotation> Rotation { get; }
    public DenseStore<Scale> Scale { get; }
    public DenseStore<Velocity> Velocity { get; }
    public DenseStore<Renderable> Renderable { get; }
    public DenseStore<SpacialData> Spacial { get; }
    public DenseStore<EntityOwnership> EntityOwnership { get; }
    public SparseStore<RigidBody> RigidBody { get; }
    public SparseStore<PhysicsBody> PhysicsBody { get; }

    /// <summary>Bodies of entities deleted since physics last looked; it destroys them and clears the list.</summary>
    public List<BodyId> DeletedBodies { get; } = [];
    public SpacialGrid Grid { get; private set; } = null!;

    /// <summary>Empties the world for a new game server instance.</summary>
    public void Reset(SpacialGridInfo gridInfo)
    {
        ClearAllEntities();
        DeletedBodies.Clear();
        _gridVersion = 0;
        Grid = new SpacialGrid(gridInfo);
    }

    /// <summary>Where to create an entity that will be placed at <paramref name="position"/>.</summary>
    public EntityGroup GroupAt(Vector3 position, i32 level = 0)
    {
        var chunk = Grid.GetChunkCoord(position, level);
        return EntityGroup.For(chunk, Grid.TryGetChunk(chunk, out var there) ? there.Entities.Length : 0);
    }

    /// <summary>Puts a new entity into the chunk of its <see cref="Position"/>, which makes players see it.</summary>
    public void Place(EntityId entity)
    {
        ref readonly var position = ref Position.Get(entity);
        var chunk = Grid.GetChunkCoord(position.Value, position.Level);
        Spacial.Set(entity, new SpacialData { CurrentChunk = chunk });
        Grid.GetChunkData(chunk).Add(entity, Version);
    }

    /// <summary>
    /// Moves entities to the chunk of their position, and notes the chunks in which a component that clients get has
    /// changed. Systems only edit components; nobody has to tell the grid. Returns the version this covers, which ends.
    /// </summary>
    [ExcludeFromInterception]
    public u32 UpdateGrid()
    {
        var pages = Spacial.PageCount;
        if (_moved.Length < pages)
        {
            var known = _moved.Length;
            Array.Resize(ref _moved, pages);
            for (var page = known; page < pages; page++) _moved[page] = [];
        }

        Query(Spacial, Position).ForEachPage(_findMoved);
        var moves = 0;
        foreach (var moved in _moved) moves += moved.Count;
        if (moves >= MinParallelMoves) LoopThreads.Shared.For(Shards, _moveShard);
        else if (moves > 0) MoveShard(0, 1);
        foreach (var moved in _moved) moved.Clear();
        return _gridVersion = CloseVersion();
    }

    [ExcludeFromInterception]
    private void FindMoved(in EntityPage page)
    {
        var positions = page.Read(Position);
        var places = page.Edit(Spacial);
        // Neighbouring entities are mostly in one chunk, which saves looking it up again.
        SpatialChunk? chunk = null;
        ChunkCoord coord = default;
        Span<u64> changed = stackalloc u64[EntityPage.Words];
        changed.Clear();
        foreach (var store in Stores)
        {
            if ((store.Type.Sync & ComponentSync.Clients) == 0 || store.LastChanged <= _gridVersion) continue;
            for (var word = 0; word < changed.Length; word++)
                changed[word] |= page.ChangedSince(store, word, _gridVersion);
        }

        for (var word = 0; word < changed.Length; word++) changed[word] &= page.Present[word];
        foreach (var slot in new MaskedMembers(MemoryMarshal.AsBytes(changed)))
        {
            var current = places[slot].CurrentChunk;
            if (chunk is null || coord != current) chunk = Grid.GetChunkData(coord = current);
            chunk.Touch(Version);
            ref readonly var position = ref positions[slot];
            var now = Grid.GetChunkCoord(position.Value, position.Level);
            if (now == current) continue;
            places[slot].CurrentChunk = now;
            page.MarkChanged(Spacial, slot >> 6, 1UL << slot);
            _moved[page.Index].Add(new Move(page.Id(slot), current, now));
        }
    }

    /// <summary>
    /// Updates the members of one share of the chunks. Every chunk belongs to one shard, which sees its moves in the
    /// order of the pages, so members end up in the same order however many threads there are.
    /// </summary>
    [ExcludeFromInterception]
    private void MoveShard(i32 shard, i32 shards)
    {
        foreach (var moved in _moved)
        {
            foreach (ref readonly var move in CollectionsMarshal.AsSpan(moved))
            {
                if (move.FromHash % (u32)shards == shard && Grid.TryGetChunk(move.From, out var from))
                    from.Remove(move.Entity, Version);
                if (move.ToHash % (u32)shards == shard) Grid.GetChunkData(move.To).Add(move.Entity, Version);
            }
        }
    }

    private readonly record struct Move(EntityId Entity, ChunkCoord From, ChunkCoord To)
    {
        public readonly u32 FromHash = (u32)From.GetHashCode();
        public readonly u32 ToHash = (u32)To.GetHashCode();
    }

    public override bool DeleteEntity(EntityId id)
    {
        if (Spacial.TryGet(id, out var spacial) && Grid.TryGetChunk(spacial.CurrentChunk, out var chunk))
            chunk.Remove(id, Version);
        if (PhysicsBody.TryGet(id, out var body)) DeletedBodies.Add(body.Body);
        return base.DeleteEntity(id);
    }

    public void DoLocked(Action action)
    {
        using var trace = Instrumentation.NamedTrace("DoLocked");
        try
        {
            var waitStarted = Stopwatch.GetTimestamp();
            _semaphore.Wait();
            _metrics.WorldLockAcquired(waitStarted);
            trace?.AddEvent(new ActivityEvent("Acquired Lock"));
            action();
            trace?.AddEvent(new ActivityEvent("Finished Action"));
        }
        finally
        {
            _semaphore.Release();
        }
    }
}
