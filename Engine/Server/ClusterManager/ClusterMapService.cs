using Engine.Common.Core;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.Core.Config;
using Engine.Server.Core.Management;
using Engine.Server.Core.SpacialPartitioning;

namespace Engine.Server.ClusterManager;

/// <summary>
/// Manages the cluster map and assigns regions to game servers
/// </summary>
public class ClusterMapService(ClusterConfiguration configuration, ILogger<ClusterMapService> logger)
{
    private readonly ClusterMap _clusterMap = new();
    private readonly ServerMap _serverMap = new();
    private readonly Lock _lock = new();

    private readonly ServerIdAllocator _serverIds = new();
    private readonly RegionAllocator _regions = configuration.CreateRegions();

    public ClusterMap ClusterMap => _clusterMap;
    public ServerMap ServerMap => _serverMap;

    /// <summary>
    /// Register a new server; it has no region until <see cref="TryAssignRegion"/>
    /// </summary>
    public ServerId RegisterServer(string name, string address)
    {
        using var _ = _lock.EnterScope();

        var serverId = _serverIds.Allocate();
        _serverMap.RegisterServer(new ServerInfo(
            serverId,
            name,
            address,
            0, // management and game port: known once the server is ready
            0,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            false
        ));
        logger.LogInformation("Registered server {ServerId} ({Name}) at {Address}", serverId, name, address);
        return serverId;
    }

    /// <summary>
    /// Give a server a region that no other one has
    /// </summary>
    /// <returns>False if there is none.</returns>
    public bool TryAssignRegion(ServerId serverId, out RegionAssignment assignment)
    {
        using var _ = _lock.EnterScope();

        assignment = default;
        if (!_regions.TryAllocate(serverId, out var area)) return false;

        assignment = new RegionAssignment(serverId, area, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _clusterMap.AssignRegion(assignment);
        logger.LogInformation("Assigned region to server {ServerId}: {Area}", serverId, area.ToReadableSpan());
        return true;
    }

    /// <summary>
    /// Mark a server as ready to accept connections
    /// </summary>
    public void MarkServerReady(ServerId serverId, i32 gamePort, i32 managementPort)
    {
        if (_serverMap.TryGetServer(serverId, out var serverInfo))
        {
            serverInfo = serverInfo with
            {
                IsReady = true,
                GamePort = gamePort,
                ManagementPort = managementPort
            };
            _serverMap.RegisterServer(serverInfo);
            logger.LogInformation("Server {ServerId} is now ready", serverId);
        }
        else
        {
            logger.LogWarning("Attempted to mark unknown server {ServerId} as ready", serverId);
        }
    }

    /// <summary>
    /// Unregister a server and free its regions
    /// </summary>
    public void UnregisterServer(ServerId serverId)
    {
        using var _ = _lock.EnterScope();

        if (_clusterMap.GetServerRegion(serverId, out var region))
            logger.LogWarning("Unregistered server {ServerId}, freed {Region}", serverId, region);
        _clusterMap.UnassignServer(serverId);
        _serverMap.UnregisterServer(serverId);
        _regions.Release(serverId);
        _serverIds.Release(serverId);
    }

    /// <summary>
    /// Get the full cluster state for a newly connected server
    /// </summary>
    public (RegionAssignment[] assignments, ServerInfo[] servers) GetClusterState()
    {
        using var _ = _lock.EnterScope();

        return (
            _clusterMap.ExportAssignments().ToArray(),
            _serverMap.ExportServers().ToArray()
        );
    }

    /*/// <summary>
    /// Find neighboring servers for a given server (based on region borders)
    /// Uses the optimized ClusterMap method that works on region boundaries
    /// </summary>
    public HashSet<ServerId> GetNeighboringServers(ServerId serverId)
    {
        using var _ = _lock.EnterScope();

        var neighbors = new HashSet<ServerId>();
        var regions = _clusterMap.GetServerRegions(serverId).ToList();

        foreach (var region in regions)
        {
            // Use the optimized region-based neighbor detection
            var regionNeighbors = _clusterMap.GetNeighboringServersByRegion(region);
            neighbors.UnionWith(regionNeighbors);
        }

        return neighbors;
    }*/

}
