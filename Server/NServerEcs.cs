using System.Diagnostics;
using Common;
using Common.Ecs;
using Common.SpacialPartitioning;
using Server.Common.Core;

namespace Server;

/// <summary>A worker's world. Everything touches it under the world lock (<see cref="DoLocked"/>).</summary>
public class NServerEcs : EcsWorld
{
    private readonly ServerMetrics _metrics;
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public NServerEcs(ServerMetrics metrics) : base(EcsSide.Server)
    {
        _metrics = metrics;
        Position = Dense<Position>();
        Rotation = Dense<Rotation>();
        Scale = Dense<Scale>();
        Velocity = Dense<Velocity>();
        Renderable = Dense<Renderable>();
        Spacial = Dense<SpacialData>();
        EntityOwnership = Dense<EntityOwnership>();
    }

    public DenseStore<Position> Position { get; }
    public DenseStore<Rotation> Rotation { get; }
    public DenseStore<Scale> Scale { get; }
    public DenseStore<Velocity> Velocity { get; }
    public DenseStore<Renderable> Renderable { get; }
    public DenseStore<SpacialData> Spacial { get; }
    public DenseStore<EntityOwnership> EntityOwnership { get; }
    public SpacialGrid Grid { get; private set; } = null!;

    /// <summary>Empties the world for a new game server instance.</summary>
    public void Reset(SpacialGridInfo gridInfo)
    {
        ClearAllEntities();
        Grid = new SpacialGrid(gridInfo);
    }

    /// <summary>Puts a new entity into the chunk of its <see cref="Position"/>, which makes players see it.</summary>
    public void Place(EntityId entity)
    {
        ref readonly var position = ref Position.Get(entity);
        var chunk = Grid.GetChunkCoord(position.Value, position.Level);
        Spacial.Set(entity, new SpacialData { CurrentChunk = chunk });
        Grid.GetChunkData(chunk).Add(entity, Version);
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
