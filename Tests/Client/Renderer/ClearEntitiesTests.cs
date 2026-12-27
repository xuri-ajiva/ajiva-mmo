using Engine.Client.Core.Game;
using Engine.Client.Renderer.ClientCommon;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests.Client.Renderer;

/// <summary>A replay starts, and a rejoin after it starts, from an empty world in the same level.</summary>
public sealed class ClearEntitiesTests
{
    private static readonly SpacialGridInfo GridInfo = new(new ChunkCoord(16, 16, 16, 1));
    private static readonly ChunkCoord Chunk = new(9, 0, 0, 0);
    private static readonly NetEntId Entity = new(new ServerId(1), new EntityId(5, 1));

    [Fact]
    public void Clearing_removes_every_entity_and_keeps_the_grid_for_the_next_chunk_load()
    {
        var world = new NClientEcsWorld();
        var logic = new ClientGameLogic(world, null!, NullLogger<ClientGameLogic>.Instance);
        logic.InitializeSpacialGrid(GridInfo);
        logic.HandleChunkLoad(0, Chunk, [Entity], []);
        Assert.Equal(1, logic.EntityCount);

        logic.ClearEntities();

        Assert.Equal(0, logic.EntityCount);
        Assert.Equal(0, world.EntityCount);
        Assert.Equal(GridInfo, logic.Grid?.GridInfo);
        Assert.False(logic.Grid!.TryGetChunk(Chunk, out _));

        logic.HandleChunkLoad(0, Chunk, [Entity], []);
        Assert.Equal(1, logic.EntityCount);
    }
}
