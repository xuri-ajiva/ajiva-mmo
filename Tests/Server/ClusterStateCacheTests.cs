using Engine.Common.Core.SpacialPartitioning;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.Core.Management;
using Engine.Server.Core.SpacialPartitioning;
using Xunit;

namespace Tests.Server;

/// <summary>Every update from the cluster manager is the full state.</summary>
public sealed class ClusterStateCacheTests
{
    private static readonly ServerId Me = new(1), East = new(2), West = new(3), Far = new(4);

    private readonly ClusterStateCache _cache = new(NullLogger<ClusterStateCache>.Instance);

    [Fact]
    public void An_update_replaces_the_regions_and_servers_of_the_last_one()
    {
        _cache.UpdateClusterMap([Region(Me, 0), Region(East, 4), Region(West, -4)]);
        _cache.UpdateServerMap([Server(Me), Server(East), Server(West)]);

        _cache.UpdateClusterMap([Region(Me, 0), Region(West, -4)]);
        _cache.UpdateServerMap([Server(Me), Server(West)]);

        Assert.False(_cache.ClusterMap.GetServerRegion(East, out _));
        Assert.False(_cache.ServerMap.TryGetServer(East, out _));
        Assert.Equal([Me, West], _cache.ServerMap.GetAllServers().Select(s => s.ServerId).OrderBy(s => s.Value));
        Assert.Equal([West], _cache.GetNeighboringServers(Region(Me, 0)));
    }

    [Fact]
    public void Every_bordering_server_is_a_neighbour()
    {
        _cache.UpdateClusterMap([Region(Me, 0), Region(East, 4), Region(West, -4), Region(Far, 12)]);

        Assert.Equal([East, West], _cache.GetNeighboringServers(Region(Me, 0)).OrderBy(s => s.Value));
    }

    /// <summary>A 4-chunk-wide slab starting at <paramref name="x"/>.</summary>
    private static RegionAssignment Region(ServerId server, i32 x)
        => new(server, new HyperAreaCoord(new ChunkCoord(x, 0, 0, 0), new ChunkExtent(4, 4, 4, 1)), 0);

    private static ServerInfo Server(ServerId id) => new(id, $"worker {id.Value}", "127.0.0.1", 0, 0, 0, true);
}
