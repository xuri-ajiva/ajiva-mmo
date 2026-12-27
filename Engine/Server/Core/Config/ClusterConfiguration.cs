using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.Core.Management;

namespace Engine.Server.Core.Config;

public class ClusterConfiguration
{
    public u16 EntryPort { get; set; }
    public u16 ManagementPort { get; set; }
    public ChunkCoord GridSize { get; set; } = new(16, 16, 16, 1);
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// The side of the world in metres; its middle is the origin. Nothing outside belongs to a server. Without it, the
    /// world is <see cref="RegionAllocator.DefaultExtent"/> chunks in every direction.
    /// </summary>
    public f32? WorldSize { get; set; }

    /// <summary>Into how many regions the world is split along x and z. It takes a server for each to have all of it.</summary>
    public i32 RegionColumns { get; set; } = 2;

    /// <inheritdoc cref="RegionColumns"/>
    public i32 RegionRows { get; set; } = 2;

    public RegionAllocator CreateRegions() => new(WorldSize is { } size
        ? (i32)MathF.Ceiling(size / 2 / Math.Min(GridSize.X, GridSize.Z))
        : RegionAllocator.DefaultExtent, RegionColumns, RegionRows);

    /// <summary>
    /// How players connect to the game servers: the scheme of a <see cref="Engine.Common.Core.Networking.Link.LinkAddress"/>. The web
    /// proxy only knows <c>quic</c>.
    /// </summary>
    public string PlayerTransport { get; set; } = LinkTransports.DefaultScheme;

    /// <summary>The level clients are told to load. Workers collide with the same one (<see cref="ServerConfiguration.Level"/>).</summary>
    public string Level { get; set; } = "Sponza";

    /// <summary>
    /// What levels generate anew for each cluster comes from it. Another one each time the cluster manager starts, unless
    /// it is set.
    /// </summary>
    public u64 WorldSeed { get; set; } = (u64)Random.Shared.NextInt64();
}