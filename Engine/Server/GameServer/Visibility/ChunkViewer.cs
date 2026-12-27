using Engine.Common.Core.SpacialPartitioning;

namespace Engine.Server.GameServer.Visibility;

/// <summary>What one player has of the world. <see cref="ChunkVisibility"/> keeps it up to date.</summary>
public sealed class ChunkViewer
{
    /// <summary>Where the player is; set it before <see cref="ChunkVisibility.Plan"/>.</summary>
    public ChunkCoord Chunk { get; set; }

    /// <summary>The chunks the player has, each with the world version it has seen.</summary>
    public Dictionary<ChunkCoord, u32> Seen { get; } = [];

    /// <summary>The chunks that got too far away in the last plan, which the player must be told to drop.</summary>
    public List<ChunkCoord> Unloaded { get; } = [];

    /// <summary>What the player gets in the last plan, as indices into <see cref="ChunkVisibility.Deliveries"/>.</summary>
    public List<i32> Deliveries { get; } = [];

    /// <summary>The chunks to send in this plan, by index, with the version the player has of each.</summary>
    internal List<(i32 Chunk, u32 Seen)> Due { get; } = [];

    /// <summary>The <see cref="Chunk"/> for which far chunks were last dropped.</summary>
    internal ChunkCoord? CheckedAt { get; set; }
}
