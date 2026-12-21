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
}