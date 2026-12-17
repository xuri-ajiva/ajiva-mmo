using System.Diagnostics;
using Common;
using Common.Ecs;
using Common.Networking.Link;
using Common.Networking.Rpc;
using Common.Rpc;
using Common.Systems;
using Server.Core;
using Server.Common.Core;
using Server.Visibility;
using Interception;

namespace Server.Systems;

/// <summary>
/// Keeps entities in the chunk they are in and streams the chunks around each player to it.
/// </summary>
public class ChunkSystem(
    ILogger<ChunkSystem> logger,
    NServerEcs world,
    GameServerInstanceConfig config,
    ServerMetrics metrics,
    RpcSystemRegistry registry)
    : IServerSystem
{
    private readonly ChunkVisibility _visibility = new();

    /// <summary>One per thread that sends.</summary>
    private readonly ChunkSender[] _senders =
        [.. Enumerable.Range(0, LoopThreads.Shared.Width).Select(_ => new ChunkSender(world, registry))];

    private NetworkSystem _networkSystem = null!;

    /// <summary>The version that <see cref="NServerEcs.UpdateGrid"/> last covered.</summary>
    private u32 _gridVersion;

    // Of the current tick; only touched under the world lock.
    private readonly List<ConnectionContext> _players = [];
    private readonly List<ChunkViewer> _viewers = [];
    private readonly List<IRpcOutbound> _held = [];
    private i32 _nextDelivery;

    public Task InitializeAsync(ISystemManager manager, CancellationToken token = default)
    {
        _networkSystem = manager.GetSystem<NetworkSystem>()!;
        logger.LogInformation("Chunk system initialized");
        return Task.CompletedTask;
    }

    public void Tick(UpdateInfo info)
    {
        using var update = Instrumentation.Trace(ActivityKind.Server);

        using (Instrumentation.NamedTrace("SpatialPartitioning"))
            world.DoLocked(() => _gridVersion = world.UpdateGrid());

        using (Instrumentation.NamedTrace("ChunkUpdates"))
            world.DoLocked(SendChunks);
    }

    private void SendChunks()
    {
        _players.Clear();
        _viewers.Clear();
        foreach (var player in _networkSystem._connectionContexts.Values)
        {
            // It gets everything it missed once it has caught up.
            if (player.Connection.IsSendCongested) continue;
            player.View.Chunk = world.Grid.GetChunkCoord(player.Position.Value, player.Position.Level);
            _players.Add(player);
            _viewers.Add(player.View);
        }

        using (Instrumentation.NamedTrace("PlanChunks"))
            _visibility.Plan(world.Grid, _viewers, _gridVersion);

        HoldStreams();
        try
        {
            using var send = Instrumentation.NamedTrace("SendChunks");
            foreach (var player in _players) SendUnloads(player);
            _nextDelivery = 0;
            LoopThreads.Shared.For(_senders.Length, SendDeliveries);
        }
        finally
        {
            using var flush = Instrumentation.NamedTrace("FlushStreams");
            foreach (var stream in _held) stream.Release();
        }

        i64 sent = 0, bytes = 0;
        foreach (var sender in _senders)
        {
            sent += sender.Sent;
            bytes += sender.SentBytes;
            foreach (var (target, chunk, error) in sender.Failures)
            {
                if (_networkSystem._connectionContexts.TryGetValue((LinkServerConnection)target, out var player) &&
                    HandleSendFailure(player, error))
                    continue;
                logger.LogError(error, "Could not send chunk {Chunk} to {Client}", chunk, target);
            }
        }

        metrics.ChunkUpdatesSent(sent, bytes);
    }

    /// <summary>A player gets a hundred or more small calls per tick, which are cheaper to transport as one write.</summary>
    private void HoldStreams()
    {
        _held.Clear();
        foreach (var player in _players)
        {
            try
            {
                var stream = player.Connection.StreamHandler.GetStreamFor<IWorldStream>();
                stream.Hold();
                _held.Add(stream);
            }
            catch (RpcException e) when (HandleSendFailure(player, e))
            {
            }
        }
    }

    /// <summary>Takes deliveries until none are left. A chunk's calls to one player can't overtake each other: there is one per tick.</summary>
    [ExcludeFromInterception]
    private void SendDeliveries(i32 index)
    {
        var sender = _senders[index];
        sender.Reset();
        var deliveries = _visibility.Deliveries;
        while (Interlocked.Increment(ref _nextDelivery) - 1 is var next && next < deliveries.Count)
        {
            var delivery = deliveries[next];
            sender.Targets.Clear();
            foreach (var viewer in _visibility.Viewers(delivery))
                sender.Targets.Add(_players[ChunkVisibility.Viewer(viewer)].Connection);
            sender.Send(config.Id, delivery);
        }
    }

    private void SendUnloads(ConnectionContext player)
    {
        foreach (var coord in player.View.Unloaded)
        {
            try
            {
                player.World.ChunkUnload(coord);
            }
            catch (RpcException e) when (HandleSendFailure(player, e))
            {
                return;
            }
        }
    }

    /// <summary>The player left: its entity leaves its chunk, which the players that see it are told like any change.</summary>
    public void RemovePlayerFromChunks(ConnectionContext context)
    {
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
