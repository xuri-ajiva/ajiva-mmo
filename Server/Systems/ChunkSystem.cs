using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Common;
using Common.Ecs;
using Common.Networking.Link;
using Common.Networking.Rpc;
using Common.Rpc;
using Common.SpacialPartitioning;
using Common.Systems;
using Interception;
using Server.Core;
using Server.Common.Core;

namespace Server.Systems;

/// <summary>
/// Keeps entities in the chunk they are in and streams the chunks around each player to it.
/// </summary>
/// <remarks>
/// Every player remembers the world version it has seen of each chunk (<see cref="ConnectionContext.SeenChunks"/>), and
/// an update contains what changed since then. So which players get a chunk in which tick is only a question of
/// bandwidth, never of correctness.
/// </remarks>
public class ChunkSystem(
    ILogger<ChunkSystem> logger,
    NServerEcs world,
    GameServerInstanceConfig config,
    ServerMetrics metrics,
    RpcSystemRegistry registry)
    : IServerSystem
{
    /// <summary>Calls built together before they are sent; bounds the memory they need.</summary>
    private const i32 MaxCalls = 512;

    private const i32 MinParallelCalls = 8;

    private ServerId _serverId = ServerId.Invalid;

    private NetworkSystem _networkSystem = null!;

    // Chunk visibility settings
    private const i32 MaxSendRangeChunks = 16;
    private const i32 MinSendRangeChunks = 4;
    private i32 _currentSendRangeChunks = MinSendRangeChunks;
    private i32 _rangeStep;
    private const i32 MaxRangeSteps = 100;

    /// <summary>The version that <see cref="NServerEcs.UpdateGrid"/> last covered.</summary>
    private u32 _gridVersion;

    // Reused every tick; only touched under the world lock.
    private readonly List<(ConnectionContext Context, ChunkCoord Chunk)> _playerChunks = [];
    private readonly List<(ConnectionContext Context, u32 Seen)> _recipients = [];
    private readonly List<NetEntId> _removed = [];
    private readonly List<NetEntId> _added = [];
    private readonly List<ChunkCall> _calls = [];
    private i32 _callCount;
    private Action<i32> _buildCall = null!;
    private readonly LinkMulticast<IWorldStream> _multicast = new(registry);

    public Task InitializeAsync(ISystemManager manager, CancellationToken token = default)
    {
        _networkSystem = manager.GetSystem<NetworkSystem>()!;
        _buildCall = BuildCall;
        logger.LogInformation("Chunk system initialized");
        return Task.CompletedTask;
    }

    public void Tick(UpdateInfo info)
    {
        _serverId = config.Id;
        using var update = Instrumentation.Trace(ActivityKind.Server);

        UpdateSendRange();

        using (Instrumentation.NamedTrace("SpatialPartitioning"))
            world.DoLocked(() => _gridVersion = world.UpdateGrid());

        using (Instrumentation.NamedTrace("ChunkUpdates"))
            world.DoLocked(SendChunks);
    }

    private void UpdateSendRange()
    {
        var t = (f32)_rangeStep / MaxRangeSteps; // 0..1
        _currentSendRangeChunks = (i32)(MinSendRangeChunks + t * (MaxSendRangeChunks - MinSendRangeChunks));
        _rangeStep = (_rangeStep + 1) % (MaxRangeSteps + 1);
    }

    // PROTOTYPE: checks every chunk against every player each tick. A real version keeps the subscribers of each chunk
    // and only updates them when a player crosses into another chunk.
    [TraceInterception]
    public void SendChunks()
    {
        _playerChunks.Clear();
        foreach (var context in _networkSystem._connectionContexts.Values)
        {
            var playerChunk = world.Grid.GetChunkCoord(context.Position.Value, context.Position.Level);
            _playerChunks.Add((context, playerChunk));
            UnloadFarChunks(context, playerChunk);
        }

        if (_playerChunks.Count == 0) return;
        i64 sent = 0, sentBytes = 0;
        foreach (var (coord, chunk) in world.Grid.Chunks)
        {
            _recipients.Clear();
            foreach (var (context, playerChunk) in _playerChunks)
            {
                if (playerChunk.PosDistanceTo(coord) > _currentSendRangeChunks) continue;
                if (!context.SeenChunks.TryGetValue(coord, out var seen))
                {
                    if (chunk.Entities.IsEmpty) continue;
                    seen = ChunkUpdate.NothingSeen;
                }
                else if (seen >= chunk.LastChanged) continue;
                else if (!chunk.RemembersSince(seen)) seen = ChunkUpdate.NothingSeen;

                _recipients.Add((context, seen));
                context.SeenChunks[coord] = _gridVersion;
            }

            // Players that have seen the same version get the same call, serialized once.
            _recipients.Sort(static (left, right) => left.Seen.CompareTo(right.Seen));
            var recipients = CollectionsMarshal.AsSpan(_recipients);
            while (!recipients.IsEmpty)
            {
                var seen = recipients[0].Seen;
                var call = NextCall();
                (call.Coord, call.Chunk, call.Seen) = (coord, chunk, seen);
                while (!recipients.IsEmpty && recipients[0].Seen == seen)
                {
                    call.Targets.Add(recipients[0].Context.Connection);
                    recipients = recipients[1..];
                }

                if (_callCount == MaxCalls) Flush();
            }
        }

        Flush();
        metrics.ChunkUpdatesSent(sent, sentBytes);

        void Flush()
        {
            var (calls, bytes) = SendCalls();
            sent += calls;
            sentBytes += bytes;
        }
    }

    private void UnloadFarChunks(ConnectionContext context, ChunkCoord playerChunk)
    {
        // Removing while enumerating a Dictionary is allowed.
        foreach (var coord in context.SeenChunks.Keys)
        {
            if (coord.PosDistanceTo(playerChunk) <= MaxSendRangeChunks) continue;
            context.SeenChunks.Remove(coord);
            try
            {
                context.World.ChunkUnload(coord);
            }
            catch (RpcException e) when (HandleSendFailure(context, e))
            {
            }
        }
    }

    /// <summary>Takes the next call to fill; its targets are empty.</summary>
    [ExcludeFromInterception]
    private ChunkCall NextCall()
    {
        if (_callCount == _calls.Count) _calls.Add(new ChunkCall());
        var call = _calls[_callCount++];
        call.Targets.Clear();
        return call;
    }

    /// <summary>Builds the collected calls on several threads, then sends them from this one, in order.</summary>
    private (i64 Sent, i64 Bytes) SendCalls()
    {
        if (_callCount >= MinParallelCalls) Parallel.For(0, _callCount, _buildCall);
        else for (var i = 0; i < _callCount; i++) BuildCall(i);

        i64 sent = 0, bytes = 0;
        foreach (var call in CollectionsMarshal.AsSpan(_calls)[.._callCount])
        {
            var reached = Send(call);
            sent += reached;
            bytes += reached * ((i64)(call.Update.Removed.Count + call.Update.Added.Count) *
                Unsafe.SizeOf<NetEntId>() + call.Update.Components.Count);
        }

        _callCount = 0;
        return (sent, bytes);
    }

    private void BuildCall(i32 index)
    {
        var call = _calls[index];
        call.Update.Build(world, world.Grid.GridInfo, call.Coord, call.Chunk, call.Seen);
    }

    /// <returns>How many of the call's targets it reached.</returns>
    [ExcludeFromInterception]
    private i32 Send(ChunkCall call)
    {
        _multicast.Targets.Clear();
        _multicast.Targets.AddRange(call.Targets);
        _added.Clear();
        _removed.Clear();
        foreach (var entity in call.Update.Added) _added.Add(new NetEntId(_serverId, entity));
        foreach (var entity in call.Update.Removed) _removed.Add(new NetEntId(_serverId, entity));
        var added = CollectionsMarshal.AsSpan(_added);
        var components = CollectionsMarshal.AsSpan(call.Update.Components);
        if (call.Seen == ChunkUpdate.NothingSeen) _multicast.Proxy.ChunkLoad(call.Coord, added, components);
        else _multicast.Proxy.ChunkUpdate(call.Coord, CollectionsMarshal.AsSpan(_removed), added, components);

        foreach (var (target, error) in _multicast.Failures)
        {
            if (_networkSystem._connectionContexts.TryGetValue((LinkServerConnection)target, out var context) &&
                HandleSendFailure(context, error))
                continue;
            logger.LogError(error, "Could not send chunk {Chunk} to {Client}", call.Coord, target);
        }

        return call.Targets.Count - _multicast.Failures.Count;
    }

    /// <summary>One chunk for the players that have seen the same version of it.</summary>
    private sealed class ChunkCall
    {
        public ChunkCoord Coord;
        public SpatialChunk Chunk = null!;
        public u32 Seen;
        public readonly List<IRpcContext> Targets = [];
        public readonly ChunkUpdate Update = new();
    }

    /// <summary>The player left: its entity leaves its chunk, which the players that see it are told like any change.</summary>
    public void RemovePlayerFromChunks(ConnectionContext context)
    {
        context.SeenChunks.Clear();
        world.DeleteEntity(context.PrimaryEntity);
        context.PrimaryEntity = EntityId.Invalid;
    }

    /// <summary>A send to one player failed. Returns true if that is expected and the tick can go on.</summary>
    private bool HandleSendFailure(ConnectionContext context, RpcException exception)
    {
        switch (exception)
        {
            case RpcConnectionClosedException:
                return true; // leaving; NetworkSystem forgets it on disconnect
            case RpcSystemNotAvailableException:
                logger.LogWarning("Player {Client} doesn't implement {System}; kicking it", context, nameof(IWorldStream));
                context.Kick();
                return true;
            default:
                return false;
        }
    }
}
