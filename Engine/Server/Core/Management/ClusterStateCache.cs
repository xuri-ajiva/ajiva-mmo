using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.Core.SpacialPartitioning;

namespace Engine.Server.Core.Management;

/// <summary>
/// The worker's copy of the cluster manager's maps. Every update carries the full state and replaces the map, so a
/// server that left or a region that moved is gone from it. Readers on other threads see one map or the next,
/// never a mix.
/// </summary>
public class ClusterStateCache(ILogger<ClusterStateCache> logger)
{
    private volatile ClusterMap _clusterMap = new();
    private volatile ServerMap _serverMap = new();

    public ClusterMap ClusterMap => _clusterMap;
    public ServerMap ServerMap => _serverMap;

    public void UpdateClusterMap(RegionAssignment[] assignments)
    {
        var map = new ClusterMap();
        foreach (var assignment in assignments)
            map.AssignRegion(assignment);
        _clusterMap = map;
        logger.LogInformation("Cluster map updated with {Count} assignments", assignments.Length);
    }

    public void UpdateServerMap(ServerInfo[] servers)
    {
        var map = new ServerMap();
        foreach (var server in servers)
            map.RegisterServer(server);
        _serverMap = map;
        logger.LogInformation("Server map updated with {Count} servers", servers.Length);
    }

    /// <summary>The servers whose regions border <paramref name="query"/>'s, as of the latest update.</summary>
    public HashSet<ServerId> GetNeighboringServers(RegionAssignment query)
        => query.ServerId == ServerId.Invalid ? [] : _clusterMap.GetNeighboringServersByRegion(query);
}
