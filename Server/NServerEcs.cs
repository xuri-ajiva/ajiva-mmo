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
        Grips = new BodyGrips(this, Mirrors.Contains);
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

    public SpacialGrid Grid { get; private set; } = null!;

    /// <summary>The chunks this server owns, or null for all.</summary>
    private HyperAreaCoord? _region;

    /// <summary>Per page, the entities <see cref="FindMoved"/> saw outside the region.</summary>
    private List<EntityId>[] _foundStrays = [];

    /// <summary>
    /// Entities seen outside this server's region, which another server should take over
    /// (<see cref="Border.BorderHandover"/>). Until it does they stay in the last chunk of the region
    /// (<see cref="ChunkFor"/>), so players go on seeing them. May still hold some that came back or are gone.
    /// </summary>
    public HashSet<EntityId> Strays { get; } = [];

    /// <summary>
    /// Copies of entities that other servers have near the border (<see cref="Border.BorderMirrors"/>), so that this
    /// server's bodies collide with them. They are in no chunk, so nobody is sent them.
    /// </summary>
    public HashSet<EntityId> Mirrors { get; } = [];

    /// <summary>
    /// Player-controlled entities owned directly by <see cref="ConnectionContext"/>; never handed over across borders
    /// because each worker manages its own player entity from <c>IPlayerInput.Move</c>.
    /// </summary>
    public HashSet<EntityId> Players { get; } = [];

    /// <summary>What players hold (<c>IPlayerInput.Hold</c>); physics pulls it to them.</summary>
    public BodyGrips Grips { get; }

    /// <summary>Empties the world for a new game server instance.</summary>
    /// <param name="region">The chunks it owns; null if there are no others.</param>
    public void Reset(SpacialGridInfo gridInfo, HyperAreaCoord? region = null)
    {
        _region = region;
        Strays.Clear();
        Mirrors.Clear();
        Players.Clear();
        Grips.Clear();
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

    /// <summary>
    /// The chunk an entity at <paramref name="position"/> belongs in: the one it is in, or if that is another server's,
    /// the nearest one of this server.
    /// </summary>
    public ChunkCoord ChunkFor(in Position position, out bool outside)
    {
        var chunk = Grid.GetChunkCoord(position.Value, position.Level);
        outside = _region is { } region && !region.Contains(chunk);
        if (!outside) return chunk;
        var (min, max) = (_region!.Value.Min, _region.Value.Max);
        return new ChunkCoord(Math.Clamp(chunk.X, min.X, max.X - 1), Math.Clamp(chunk.Y, min.Y, max.Y - 1),
            Math.Clamp(chunk.Z, min.Z, max.Z - 1), chunk.Level);
    }

    /// <summary>Puts a new entity into the chunk of its <see cref="Position"/>, which makes players see it.</summary>
    public void Place(EntityId entity)
    {
        ref readonly var position = ref Position.Get(entity);
        var chunk = ChunkFor(position, out var outside);
        if (outside) Strays.Add(entity);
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
            Array.Resize(ref _foundStrays, pages);
            for (var page = known; page < pages; page++) (_moved[page], _foundStrays[page]) = ([], []);
        }

        Query(Spacial, Position).ForEachPage(_findMoved);
        var moves = 0;
        foreach (var moved in _moved) moves += moved.Count;
        if (moves >= MinParallelMoves) LoopThreads.Shared.For(Shards, _moveShard);
        else if (moves > 0) MoveShard(0, 1);
        foreach (var moved in _moved) moved.Clear();
        foreach (var strays in _foundStrays)
        {
            if (strays.Count == 0) continue;
            Strays.UnionWith(strays);
            strays.Clear();
        }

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
            var now = ChunkFor(position, out var outside);
            if (outside) _foundStrays[page.Index].Add(page.Id(slot));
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
