using Client.Game;
using Common.Ecs;
using Common.SpacialPartitioning;
using Common.Systems;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Client.Renderer.Tests;

/// <summary>Servers send chunks at different paces, so an entity can leave one before the next one has it.</summary>
public sealed class MovedEntityTests
{
    private static readonly ChunkCoord From = new(9, 0, 0, 0);
    private static readonly ChunkCoord To = new(10, 0, 0, 0);
    private static readonly NetEntId Entity = new(new ServerId(1), new EntityId(5, 1));

    private readonly NClientEcsWorld _world = new();
    private readonly ClientGameLogic _logic;
    private ulong _tick;

    public MovedEntityTests()
    {
        _logic = new ClientGameLogic(_world, null!, NullLogger<ClientGameLogic>.Instance);
        _logic.InitializeSpacialGrid(new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1)));
        _logic.HandleChunkLoad(0, From, [Entity], []);
        _logic.HandleChunkLoad(0, To, [], []);
        Run(0.1f);
    }

    [Fact]
    public void A_moved_entity_stays_itself_until_its_new_chunk_arrives()
    {
        var local = OnlyEntity();
        _logic.HandleChunkUpdate(0, From, [], [Entity], [To], [], []);
        Run(0.8f);
        _logic.HandleChunkUpdate(0, To, [], [], [], [Entity], []);
        Run(3);
        Assert.Equal(local, OnlyEntity());
    }

    [Fact]
    public void A_moved_entity_stays_if_its_new_chunk_came_first()
    {
        _logic.HandleChunkUpdate(0, To, [], [], [], [Entity], []);
        _logic.HandleChunkUpdate(0, From, [], [Entity], [To], [], []);
        Run(3);
        Assert.Equal(1, _logic.EntityCount);
    }

    [Fact]
    public void A_moved_entity_waits_long_for_a_chunk_this_client_has()
    {
        _logic.HandleChunkUpdate(0, From, [], [Entity], [To], [], []);
        Run(2.5f);
        _logic.HandleChunkUpdate(0, To, [], [], [], [Entity], []);
        Run(3);
        Assert.Equal(1, _logic.EntityCount);
    }

    [Fact]
    public void A_moved_entity_goes_if_its_chunk_never_adds_it()
    {
        _logic.HandleChunkUpdate(0, From, [], [Entity], [To], [], []);
        Run(3.2f);
        Assert.Equal(0, _logic.EntityCount);
    }

    [Fact]
    public void An_entity_that_moved_out_of_view_goes_at_once()
    {
        _logic.HandleChunkUpdate(0, From, [], [Entity], [new ChunkCoord(40, 0, 0, 0)], [], []);
        Run(0.1f);
        Assert.Equal(0, _logic.EntityCount);
    }

    [Fact]
    public void A_removed_entity_goes_at_once()
    {
        _logic.HandleChunkUpdate(0, From, [Entity], [], [], [], []);
        Run(0.1f);
        Assert.Equal(0, _logic.EntityCount);
    }

    private EntityId OnlyEntity()
    {
        var entities = new List<EntityId>();
        foreach (var entity in _world.Query(_world.NetState)) entities.Add(entity);
        return Assert.Single(entities);
    }

    private void Run(float seconds)
    {
        for (var time = 0f; time < seconds; time += 0.02f) _logic.Update(new UpdateInfo(++_tick, 0.02f, 0));
    }
}
