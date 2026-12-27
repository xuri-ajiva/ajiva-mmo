using Engine.Client.Core.Game;
using Engine.Client.Renderer.ClientCommon;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Common.Core.Systems;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests.Client.Renderer;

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

    /// <summary>After many departures at once a server sends the rest whole, without saying who left for where.</summary>
    [Fact]
    public void An_entity_stays_itself_if_its_old_chunk_is_sent_whole_without_it()
    {
        var local = OnlyEntity();
        _logic.HandleChunkLoad(0, From, [], []);
        Run(0.4f);
        _logic.HandleChunkUpdate(0, To, [], [], [], [Entity], []);
        Run(3);
        Assert.Equal(local, OnlyEntity());

        _logic.HandleChunkLoad(0, To, [], []); // and one that is really gone goes soon
        Run(0.8f);
        Assert.Equal(0, _logic.EntityCount);
    }

    [Fact]
    public void An_entity_that_moved_to_an_unknown_chunk_goes_unless_that_comes_soon()
    {
        var local = OnlyEntity();
        var empty = new ChunkCoord(11, 0, 0, 0); // so not sent until now
        _logic.HandleChunkUpdate(0, From, [], [Entity], [empty], [], []);
        Run(0.4f);
        _logic.HandleChunkLoad(0, empty, [Entity], []);
        Run(1);
        Assert.Equal(local, OnlyEntity());

        _logic.HandleChunkUpdate(0, empty, [], [Entity], [new ChunkCoord(40, 0, 0, 0)], [], []);
        Run(0.7f);
        Assert.Equal(0, _logic.EntityCount);
    }

    [Fact]
    public void A_removed_entity_goes_at_once()
    {
        _logic.HandleChunkUpdate(0, From, [Entity], [], [], [], []);
        Run(0.1f);
        Assert.Equal(0, _logic.EntityCount);
    }

    /// <summary>Another server takes the entity over. Both say so, and their chunks come in any order.</summary>
    [Theory]
    [InlineData("new name, new chunk, old name, old chunk")]
    [InlineData("old name, old chunk, new name, new chunk")]
    [InlineData("new name, old chunk, new chunk")]
    [InlineData("old chunk, new name, new chunk")]
    [InlineData("new name, new chunk, old chunk still has it, old chunk")]
    public void An_entity_that_changes_servers_stays_itself(string order)
    {
        var local = OnlyEntity();
        NetEntId[] from = [Entity], to = [new NetEntId(new ServerId(2), new EntityId(70, 3))];
        foreach (var step in order.Split(", "))
        {
            switch (step)
            {
                case "new name" or "old name": _logic.HandleTransferred(from, to); break;
                case "new chunk": _logic.HandleChunkUpdate(0, To, [], [], [], to, []); break;
                case "old chunk": _logic.HandleChunkUpdate(0, From, from, [], [], [], []); break;
                case "old chunk still has it": _logic.HandleChunkLoad(0, From, from, []); break;
            }

            _logic.Update(new UpdateInfo(++_tick, 0.02f, 0));
            Assert.Equal(local, OnlyEntity());
        }

        Run(4);
        Assert.Equal(local, OnlyEntity());
        Assert.Equal(to[0], _logic.GetNetworkId(local));
        Assert.Equal(local, _logic.EntityFor(from[0]));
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
