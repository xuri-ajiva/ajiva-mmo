using System.Net;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Common.Core.Systems;
using Engine.Server.Core.SpacialPartitioning;
using Engine.Server.Core.Rpc;

namespace Engine.Server.ClusterManager.Net;

public partial class ClusterServer
{
    /// <summary>
    /// Guards <see cref="_peers"/> and orders map broadcasts: every peer sees the map changes in the order they
    /// happened, even though calls from different peers are dispatched in parallel.
    /// </summary>
    private readonly Lock _stateLock = new();

    private readonly Dictionary<LinkServerConnection, ManagementConnectionContext> _peers = [];

    private string _level = configuration.Level;

    /// <summary>The addresses for players of every ready worker.</summary>
    public string[] FindGameServers()
    {
        lock (_stateLock)
        {
            return _peers.Values
                .Where(peer => peer.IsReady && peer.Connection.RemoteEndPoint is not null)
                .Select(peer => LinkAddress.From(configuration.PlayerTransport,
                    new IPEndPoint(peer.Connection.RemoteEndPoint!.Address, peer.GamePort)).ToString())
                .ToArray();
        }
    }

    /// <summary>The peer object of <paramref name="connection"/>, shared by its systems and the connection events.</summary>
    private ManagementConnectionContext Peer(LinkServerConnection connection)
        => connection.Session(() => new ManagementConnectionContext(connection, this));

    internal void Register(ManagementConnectionContext peer, string name)
    {
        var connection = peer.Connection;
        var address = connection.RemoteEndPoint?.Address.ToString()
                      ?? throw new InvalidOperationException("Worker connection has no remote address.");

        ServerId serverId;
        lock (_stateLock)
        {
            if (!_peers.ContainsKey(connection)) return; // disconnected while the call was queued
            if (peer.ServerId is { } existing)
            {
                logger.LogWarning("Worker {ServerName} ({ServerId}) registered twice; ignoring", peer.ServerName, existing);
                return;
            }

            logger.LogInformation("Registering game server {ServerName} at {RemoteEndPoint}", name, connection.RemoteEndPoint);
            serverId = clusterMapService.RegisterServer(name, address);
            peer.ServerId = serverId;
            peer.ServerName = name;
            PublishPeerCounts();
            AssignFreeRegions();
            if (!peer.HasRegion)
                logger.LogWarning("Worker {ServerName} ({ServerId}) waits: every region has a worker", name, serverId);
            BroadcastMapUpdates();
        }

        gatewayServer.NotifyServerListUpdated();
        logger.LogInformation("Game server {ServerName} ({ServerId}) registered successfully", name, serverId);
    }

    /// <summary>
    /// Starts workers that wait for a region with those that are free. The one that takes over from a worker that
    /// crashed is usually here before the crash is noticed. Call under <see cref="_stateLock"/>.
    /// </summary>
    private void AssignFreeRegions()
    {
        foreach (var peer in _peers.Values)
        {
            if (peer.HasRegion || peer.ServerId is not { } serverId) continue;
            if (!clusterMapService.TryAssignRegion(serverId, out var assignment)) return;
            peer.HasRegion = true;
            try
            {
                peer.Connection.GetProxy<IClusterWorker>().Init(serverId, _spacialInfo, assignment, _level, configuration.WorldSeed,
                    configuration.PlayerTransport);
            }
            catch (RpcException e)
            {
                // Unregistered again by OnClientDisconnected, which frees the region.
                logger.LogError(e, "Could not initialize worker {ServerName} ({ServerId}); disconnecting it", peer.ServerName, serverId);
                _ = peer.Connection.DisconnectAsync(LinkCodes.ProtocolError);
            }
        }
    }

    internal void Ready(ManagementConnectionContext peer, i32 gamePort, i32 managementPort)
    {
        var connection = peer.Connection;
        lock (_stateLock)
        {
            if (!_peers.ContainsKey(connection)) return;
            if (peer.ServerId is not { } serverId)
            {
                logger.LogWarning("Peer {RemoteEndPoint} reported ready without registering; ignoring", connection.RemoteEndPoint);
                return;
            }

            peer.GamePort = gamePort;
            peer.ManagementPort = managementPort;
            peer.IsReady = true;
            PublishPeerCounts();
            clusterMapService.MarkServerReady(serverId, gamePort, managementPort);
            logger.LogInformation("Server {ServerId} marked as ready", serverId);
            BroadcastMapUpdates();
        }

        gatewayServer.NotifyServerListUpdated();
    }

    /// <summary>Needs no lock: it only reads the clock and the ticker's fixed schedule.</summary>
    internal void AnswerClockSample(ManagementConnectionContext peer, i64 workerSentNs)
    {
        var managerNs = LocalClock.NowNs();
        try
        {
            peer.Connection.GetProxy<IClusterClockListener>().Sample(workerSentNs, managerNs,
                LocalClock.ToNs(_ticker.TickZeroTimestamp), (i64)configuration.TickInterval.TotalNanoseconds);
        }
        catch (RpcConnectionClosedException)
        {
            // Going away; OnClientDisconnected cleans up.
        }
        catch (RpcSystemNotAvailableException e)
        {
            logger.LogWarning(e, "Peer {RemoteEndPoint} asked for the clock but doesn't implement {System}",
                peer.Connection.RemoteEndPoint, nameof(IClusterClockListener));
        }
    }

    internal void Observe(ManagementConnectionContext peer)
    {
        var connection = peer.Connection;
        lock (_stateLock)
        {
            if (!_peers.ContainsKey(connection)) return;
            peer.IsObserver = true;
            PublishPeerCounts();
            logger.LogInformation("Registering observer at {RemoteEndPoint}", connection.RemoteEndPoint);
            var (assignments, servers) = clusterMapService.GetClusterState();
            SendMaps(peer, assignments, servers);
        }
    }

    internal void SwitchLevel(string level, bool clearEntities)
    {
        if (string.IsNullOrWhiteSpace(level)) return;
        lock (_stateLock)
        {
            _level = level;
            logger.LogInformation("Switching cluster level to {Level} (clearEntities={ClearEntities})", level, clearEntities);
            foreach (var peer in _peers.Values)
            {
                if (!peer.HasRegion) continue; // it gets the level with its region
                try
                {
                    peer.Connection.GetProxy<IClusterWorker>().LoadLevel(level, clearEntities);
                }
                catch (RpcException e) when (e is RpcConnectionClosedException or RpcSystemNotAvailableException)
                {
                    logger.LogDebug(e, "Could not send LoadLevel to worker {ServerId}", peer.ServerId);
                }
            }
        }

        gatewayServer.BroadcastLevel(level);
    }

    /// <summary>Call under <see cref="_stateLock"/> after a peer changed.</summary>
    private void PublishPeerCounts()
    {
        i64 registering = 0, ready = 0, observers = 0;
        foreach (var peer in _peers.Values)
        {
            if (peer.IsReady) ready++;
            else if (peer.ServerId is not null) registering++;
            if (peer.IsObserver) observers++;
        }

        metrics.SetPeers(registering, ready, observers);
    }

    /// <summary>Sends the full cluster state to every ready worker and observer. Call under <see cref="_stateLock"/>.</summary>
    private void BroadcastMapUpdates()
    {
        var (assignments, servers) = clusterMapService.GetClusterState();
        foreach (var peer in _peers.Values)
        {
            if (peer.IsReady || peer.IsObserver)
                SendMaps(peer, assignments, servers);
        }
    }

    private void SendMaps(ManagementConnectionContext peer, RegionAssignment[] assignments, ServerInfo[] servers)
    {
        try
        {
            var listener = peer.Connection.GetProxy<IClusterMapListener>();
            listener.ClusterMapUpdate(assignments);
            listener.ServerMapUpdate(servers);
        }
        catch (RpcConnectionClosedException)
        {
            // Going away; OnClientDisconnected cleans up.
        }
        catch (RpcSystemNotAvailableException e)
        {
            logger.LogWarning(e, "Peer {RemoteEndPoint} wants cluster maps but doesn't implement {System}",
                peer.Connection.RemoteEndPoint, nameof(IClusterMapListener));
        }
    }

    public void OnClientConnected(LinkServer server, LinkServerConnection connection)
    {
        lock (_stateLock)
            _peers.Add(connection, Peer(connection));
        logger.LogInformation("Cluster peer connected: {RemoteEndPoint} ({Access})", connection.RemoteEndPoint,
            connection.Access);
    }

    public void OnClientDisconnected(LinkServerConnection connection)
    {
        bool wasReady;
        lock (_stateLock)
        {
            if (!_peers.Remove(connection, out var peer)) return;
            wasReady = peer.IsReady;
            PublishPeerCounts();
            if (peer.ServerId is { } serverId)
            {
                clusterMapService.UnregisterServer(serverId);
                AssignFreeRegions();
                BroadcastMapUpdates();
            }
        }

        if (wasReady)
            gatewayServer.NotifyServerListUpdated();
        logger.LogInformation("Cluster peer disconnected: {RemoteEndPoint} ({Reason})", connection.RemoteEndPoint,
            connection.LastDisconnect);
    }

    public void OnConnectionFailed(LinkServer server, IPEndPoint? connection, Exception exception)
    {
        logger.LogWarning(exception, "Connection failed: {RemoteEndPoint}", connection);
    }
}
