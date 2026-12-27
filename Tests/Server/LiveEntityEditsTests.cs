using Engine.Server.GameServer;
using System.Diagnostics.Metrics;
using System.Numerics;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;
using Microsoft.Extensions.DependencyInjection;
using Engine.Server.Core;
using Engine.Server.GameServer.Management;
using Xunit;

namespace Tests.Server;

public sealed class LiveEntityEditsTests
{
    private readonly NServerEcs _world;
    private readonly EntityId _entity;

    public LiveEntityEditsTests()
    {
        var metrics = new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();
        _world = new NServerEcs(new ServerMetrics(metrics));
        _world.Reset(new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1)));
        _entity = Spawn();
    }

    private EntityId Spawn()
    {
        var id = _world.CreateEntity(_world.GroupAt(Vector3.One));
        _world.Position.Set(id, new Position(Vector3.One));
        _world.Place(id);
        return id;
    }

    private string? Set<T>(EntityId entity, T component) where T : struct, IEcsComponent<T> =>
        LiveEntityEdits.Set(_world, entity, T.ComponentTypeId, ComponentTypes.Get<T>().ToData(component));

    private string? Remove<T>(EntityId entity) where T : struct, IEcsComponent<T> =>
        LiveEntityEdits.Remove(_world, entity, T.ComponentTypeId);

    [Fact]
    public void A_component_is_added_changed_and_taken_away_as_a_change_players_get()
    {
        var before = _world.UpdateGrid();
        Assert.Null(Set(_entity, new PointLight { Intensity = 3 }));
        Assert.Null(Set(_entity, new PointLight { Intensity = 4 }));
        Assert.Equal(4, _world.Store<PointLight>().Get(_entity).Intensity);
        _world.UpdateGrid();
        var chunk = _world.Grid.GetChunkData(_world.Spacial.Get(_entity).CurrentChunk);
        Assert.True(chunk.LastChanged > before);

        Assert.Null(Remove<PointLight>(_entity));
        Assert.False(_world.Store<PointLight>().Has(_entity));
        Assert.NotNull(Remove<PointLight>(_entity));
    }

    [Fact]
    public void An_entity_given_a_far_position_changes_chunk()
    {
        Assert.Null(Set(_entity, new Position(new Vector3(100, 1, 1))));
        _world.UpdateGrid();
        Assert.Equal(_world.Grid.GetChunkCoord(new Vector3(100, 1, 1), 0), _world.Spacial.Get(_entity).CurrentChunk);
    }

    [Fact]
    public void A_deleted_entity_leaves_its_chunk_but_players_and_mirrors_stay()
    {
        var chunk = _world.Grid.GetChunkData(_world.Spacial.Get(_entity).CurrentChunk);
        Assert.Null(LiveEntityEdits.Delete(_world, _entity));
        Assert.False(_world.IsAlive(_entity));
        Assert.Equal(0, chunk.Entities.Length);
        Assert.NotNull(LiveEntityEdits.Delete(_world, _entity));

        var (player, mirror) = (Spawn(), Spawn());
        _world.Players.Add(player);
        _world.Mirrors.Add(mirror);
        Assert.NotNull(LiveEntityEdits.Delete(_world, player));
        Assert.NotNull(LiveEntityEdits.Delete(_world, mirror));
        Assert.True(_world.IsAlive(player) && _world.IsAlive(mirror));
    }

    [Fact]
    public void What_isnt_the_tools_to_change_stays()
    {
        Assert.NotNull(Remove<Position>(_entity));
        Assert.NotNull(Set(_entity, new SpacialData()));
        Assert.NotNull(Set(_entity, new PhysicsBody()));
        Assert.NotNull(Set(_entity, new Destructible()));
        Assert.NotNull(LiveEntityEdits.Set(_world, _entity, new ComponentTypeId(1), []));
        Assert.NotNull(LiveEntityEdits.Set(_world, _entity, Health.ComponentTypeId, [1, 2, 3]));
        Assert.False(_world.Store<Health>().Has(_entity));

        var mirror = Spawn();
        _world.Mirrors.Add(mirror);
        Assert.NotNull(Set(mirror, new Health()));
        _world.DeleteEntity(mirror);
        Assert.NotNull(Set(mirror, new Health()));
    }
}
