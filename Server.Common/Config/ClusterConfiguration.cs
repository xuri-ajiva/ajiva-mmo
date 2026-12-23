using Common.SpacialPartitioning;

namespace Server.Common.Config;

public class ClusterConfiguration
{
    public u16 EntryPort { get; set; }
    public u16 ManagementPort { get; set; }
    public ChunkCoord GridSize { get; set; } = new(16, 16, 16, 1);
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>The level clients are told to load. Workers collide with the same one (<see cref="ServerConfiguration.Level"/>).</summary>
    public string Level { get; set; } = "Sponza";

    /// <summary>
    /// What levels generate anew for each cluster comes from it. Another one each time the cluster manager starts, unless
    /// it is set.
    /// </summary>
    public u64 WorldSeed { get; set; } = (u64)Random.Shared.NextInt64();
}