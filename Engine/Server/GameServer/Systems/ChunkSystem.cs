using System.Diagnostics;
using Engine.Common.Core;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.Systems;
using Engine.Server.GameServer;
using Engine.Server.Core;
using Engine.Server.GameServer.Visibility;
using Engine.Interception;

namespace Engine.Server.GameServer.Systems;

/// <summary>
/// Keeps entities in the chunk they are in and streams the chunks around each player to it.
/// </summary>
public class ChunkSystem(
    ILogger<ChunkSystem> logger,
    NServerEcs world,
    GameServerInstanceConfig config,
    ServerMetrics metrics,
    RpcSystemRegistry registry,
    ViewSettings view)
    : IServerSystem
{
    private readonly ChunkVisibility _visibility = new(view);

    /// <summary>One per thread that sends.</summary>
    private readonly ChunkSender[] _senders =
        [.. Enumerable.Range(0, LoopThreads.Shared.Width).Select(_ => new ChunkSender(world, registry))];

    private NetworkSystem _networkSystem = null!;

    /// <summary>The version that <see cref="NServerEcs.UpdateGrid"/> last covered.</summary>
    private u32 _gridVersion;

    // Of the current tick; only touched under the world lock.
    private readonly List<ConnectionContext> _players = [];
    private readonly List<ChunkViewer> _viewers = [];

    /// <summary>The serialized <see cref="ChunkVisibility.Deliveries"/>.</summary>
    private RpcCall?[] _calls = [];

    /// <summary>The next delivery or player that no thread has taken.</summary>
    private i32 _next;

    /// <summary>How many of those a thread takes at a time.</summary>
    private const i32 Portion = 8;

    public Task InitializeAsync(ISystemManager manager, CancellationToken token = default)
    {
        _networkSystem = manager.GetSystem<NetworkSystem>()!;
        logger.LogInformation("Chunk system initialized");
        return Task.CompletedTask;
    }

    /// <summary>The tick being sent, for <see cref="IWorldStream.ChunkLoad"/>.</summary>
    private u64 _tick;

    public void Tick(UpdateInfo info)
    {
        using var update = Instrumentation.Trace(ActivityKind.Server);
        var tickSeconds = info.DeltaTime;
        _tick = info.Ticks;

        using (Instrumentation.NamedTrace("SpatialPartitioning"))
            world.DoLocked(() => _gridVersion = world.UpdateGrid());

        // Players get everything since what they have, so the last of the late ticks sends the changes of all.
        if (info.CatchingUp) return;

        using (Instrumentation.NamedTrace("ChunkUpdates"))
            world.DoLocked(() => SendChunks(tickSeconds));
    }

    private void SendChunks(f32 tickSeconds)
    {
        _players.Clear();
        _viewers.Clear();
        var behind = 0;
        foreach (var player in _networkSystem._connectionContexts.Values)
        {
            // It gets everything it missed once it has caught up.
            if (player.Backlog.IsTooMuch(player.Connection.SendBufferedBytes, tickSeconds))
            {
                behind++;
                continue;
            }

            player.FollowOwnEntity();
            player.View.Chunk = world.Grid.GetChunkCoord(player.Position.Value, player.Position.Level);
            _players.Add(player);
            _viewers.Add(player.View);
        }

        using (Instrumentation.NamedTrace("PlanChunks"))
            _visibility.Plan(world.Grid, _viewers, _gridVersion, config.InitialRegion.Area);

        if (_calls.Length < _visibility.Deliveries.Count) _calls = new RpcCall?[_visibility.Deliveries.Count * 2];
        foreach (var sender in _senders) sender.Reset();
        _next = 0;
        using (Instrumentation.NamedTrace("SerializeChunks"))
            LoopThreads.Shared.For(_senders.Length, SerializeDeliveries);
        _next = 0;
        using (Instrumentation.NamedTrace("SendChunks"))
            LoopThreads.Shared.For(_senders.Length, SendToPlayers);

        i64 sent = 0, bytes = 0;
        foreach (var sender in _senders)
        {
            sent += sender.Sent;
            bytes += sender.SentBytes;
            foreach (var (chunk, error) in sender.Unsendable) logger.LogError(error, "Could not serialize chunk {Chunk}", chunk);
            foreach (var (player, error) in sender.Failures)
            {
                if (!HandleSendFailure(player, error)) logger.LogError(error, "Could not send chunks to {Client}", player);
            }
        }

        metrics.ChunkUpdatesSent(sent, bytes, behind);
    }

    /// <summary>Takes deliveries until none are left.</summary>
    [ExcludeFromInterception]
    private void SerializeDeliveries(i32 index)
    {
        var sender = _senders[index];
        var deliveries = _visibility.Deliveries;
        while (Interlocked.Add(ref _next, Portion) - Portion is var start && start < deliveries.Count)
        {
            var end = i32.Min(start + Portion, deliveries.Count);
            for (var next = start; next < end; next++)
                _calls[next] = sender.Serialize(config.Id, deliveries[next], _tick);
        }
    }

    /// <summary>Takes players until none are left.</summary>
    [ExcludeFromInterception]
    private void SendToPlayers(i32 index)
    {
        var sender = _senders[index];
        while (Interlocked.Add(ref _next, Portion) - Portion is var start && start < _players.Count)
        {
            var end = i32.Min(start + Portion, _players.Count);
            for (var next = start; next < end; next++) sender.SendTo(_players[next], _calls);
        }
    }

    /// <summary>The player left: its entity leaves its chunk, which the players that see it are told like any change.</summary>
    public void RemovePlayerFromChunks(ConnectionContext context)
    {
        world.Players.Remove(context.PrimaryEntity);
        world.Strays.Remove(context.PrimaryEntity);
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
