using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.GameServer.Visibility;
using Xunit;

namespace Tests.Server;

public sealed class VisibilityTests
{
    private const i32 Size = 16;
    private static readonly ViewSettings View = new();

    private static readonly ViewSettings Round = new()
    {
        Shape = ViewShape.Round, Rings = [new ViewRing(1.5f, 1), new ViewRing(4.7f, 4)], KeepMargin = 0.2f,
    };

    private static readonly SpacialGridInfo Info = new(new ChunkCoord(Size, Size, Size, 1));

    [Fact]
    public void Every_chunk_is_due_once_per_interval_and_near_ones_always()
    {
        for (var distance = 0; distance <= View.KeepRange; distance++)
        {
            var interval = View.Interval(distance);
            Assert.Equal(distance <= 4 ? 1 : distance <= 8 ? 2 : distance <= 12 ? 4 : View.MaxInterval, interval);
            for (var x = -9; x < 9; x++)
            {
                var chunk = new ChunkCoord(x, 2 * x - 3, 5 - x, 0);
                var due = Enumerable.Range(0, interval * 3)
                    .Count(round => View.IsDue(chunk, distance, u32.MaxValue - 5 + (u32)round));
                Assert.Equal(3, due);
            }
        }
    }

    [Fact]
    public void A_round_view_has_everyone_in_its_range()
    {
        var random = new Random(3);
        for (var i = 0; i < 20_000; i++)
        {
            var (from, to) = (Anywhere(), Anywhere());
            var (chunk, other) = (ChunkOf(from), ChunkOf(to));
            var distance = Round.Distance(chunk, other);
            Assert.True(distance * Size <= Vector3.Distance(from, to) + 0.001f);
            if (distance <= Round.KeepRange)
                Assert.True(new[] { chunk.X - other.X, chunk.Y - other.Y, chunk.Z - other.Z }.All(d => Math.Abs(d) <= Round.Reach));
        }

        Vector3 Anywhere() => new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle()) * 12 * Size;

        static ChunkCoord ChunkOf(Vector3 at) => new((i32)(at.X / Size), (i32)(at.Y / Size), (i32)(at.Z / Size), 0);
    }

    [Fact]
    public void A_players_chunks_are_spread_evenly_over_the_rounds()
    {
        var perRound = new i32[View.MaxInterval];
        var at = new ChunkCoord(0, 0, 0, 0);
        for (var x = -(i32)View.LoadRange; x <= View.LoadRange; x++)
        for (var z = -(i32)View.LoadRange; z <= View.LoadRange; z++)
        for (var round = 0u; round < perRound.Length; round++)
        {
            var chunk = new ChunkCoord(x, 0, z, 0);
            var distance = chunk.PosDistanceTo(at);
            if (distance <= View.LoadRange && View.IsDue(chunk, distance, round)) perRound[round]++;
        }

        Assert.InRange(perRound.Max() - perRound.Min(), 0, perRound.Min() / 5);
    }

    /// <summary>
    /// Players run and jump through a world that changes everywhere. Each applies its deliveries like a client, and
    /// some are left out now and then, like congested ones. In some rounds the server is late and sends nothing, but the
    /// world moves on (<see cref="Engine.Common.Core.Systems.UpdateInfo.CatchingUp"/>). Once the world rests, all of them must have all of it.
    /// </summary>
    [Theory]
    [InlineData(ViewShape.Steps)]
    [InlineData(ViewShape.Round)]
    public void Roaming_players_end_up_with_everything_in_range(ViewShape shape)
    {
        var view = shape == ViewShape.Steps ? View : Round;
        var random = new Random(17);
        var world = new EcsWorld(EcsSide.Server);
        var positions = (DenseStore<Position>)world.Store<Position>();
        var grid = new SpacialGrid(Info);
        var entities = new List<(EntityId Id, ChunkCoord Chunk)>();
        for (var i = 0; i < 4000; i++) Spawn();
        Player[] players = [.. Enumerable.Range(0, 60).Select(_ => new Player { View = { Chunk = RandomChunk() } })];
        var visibility = new ChunkVisibility(view);
        var deliveries = 0;
        Func<EntityId, ChunkCoord> chunkOf = id => grid.GetChunkCoord(positions.Get(id).Value, 0);

        for (var round = 0; round < 300; round++)
        {
            for (var change = 0; change < 150; change++) ChangeOne();
            foreach (var player in players)
            {
                if (random.Next(3) > 0) continue;
                var at = player.View.Chunk;
                player.View.Chunk = random.Next(40) == 0
                    ? RandomChunk()
                    : at with { X = at.X + random.Next(-1, 2), Z = at.Z + random.Next(-1, 2) };
            }

            if (random.Next(4) == 0) world.CloseVersion();
            else Serve([.. players.Where(_ => random.Next(10) > 0)]);
        }

        for (var round = 0; round < view.MaxInterval; round++) Serve(players);
        Serve(players);
        Assert.Empty(visibility.Deliveries);
        Assert.True(deliveries > 10_000);

        foreach (var player in players)
        {
            var at = player.View.Chunk;
            Assert.Equal(player.View.Seen.Keys.ToHashSet(), player.Chunks.Keys.ToHashSet());
            Assert.All(player.Chunks.Keys, coord => Assert.InRange(view.Distance(at, coord), 0, view.KeepRange));
            foreach (var (coord, chunk) in grid.Chunks)
            {
                if (player.Chunks.TryGetValue(coord, out var members))
                    Assert.Equal(chunk.Entities.ToArray().Select(id => player.Entities[id]), members);
                else
                    Assert.True(chunk.Entities.IsEmpty || view.Distance(at, coord) > view.LoadRange);
                if (members is null) continue;
                var frame = WireFrame.ForChunk(coord, Info);
                foreach (var id in chunk.Entities)
                {
                    Assert.Equal(PositionWire.Encode(positions.Get(id), frame).Decode(frame),
                        player.World.Store<Position>().Get(player.Entities[id]));
                }
            }
        }

        void Serve(Player[] served)
        {
            visibility.Plan(grid, [.. served.Select(player => player.View)], world.CloseVersion());
            foreach (var player in served)
                foreach (var coord in player.View.Unloaded) Assert.True(player.Chunks.Remove(coord));
            var update = new ChunkUpdate();
            var receivers = served.SelectMany(player => player.View.Deliveries, (player, delivery) => (player, delivery))
                .ToLookup(entry => entry.delivery, entry => entry.player);
            for (var index = 0; index < visibility.Deliveries.Count; index++)
            {
                deliveries++;
                var delivery = visibility.Deliveries[index];
                update.Build(world, Info, delivery.Coord, delivery.Chunk, delivery.Seen, chunkOf);
                Assert.Equal(delivery.Viewers, receivers[index].Count());
                foreach (var player in receivers[index]) player.Receive(delivery, update);
            }
        }

        void Spawn()
        {
            var chunk = RandomChunk();
            var id = world.CreateEntity();
            positions.Set(id, RandomPosition(chunk));
            grid.GetChunkData(chunk).Add(id, world.Version);
            entities.Add((id, chunk));
        }

        void ChangeOne()
        {
            var index = random.Next(entities.Count);
            var (id, chunk) = entities[index];
            switch (random.Next(4))
            {
                case 0:
                    grid.GetChunkData(chunk).Remove(id, world.Version);
                    world.DeleteEntity(id);
                    entities.RemoveAt(index);
                    Spawn();
                    break;
                case 1:
                    var target = chunk with { X = chunk.X + random.Next(-1, 2) };
                    positions.Set(id, RandomPosition(target));
                    grid.MoveEntity(id, chunk, target, world.Version);
                    grid.GetChunkData(target).Touch(world.Version);
                    entities[index] = (id, target);
                    break;
                default:
                    positions.Set(id, RandomPosition(chunk));
                    grid.GetChunkData(chunk).Touch(world.Version);
                    break;
            }
        }

        ChunkCoord RandomChunk() => new(random.Next(-20, 20), random.Next(2), random.Next(-20, 20), 0);

        Position RandomPosition(ChunkCoord chunk) => new(WireFrame.ForChunk(chunk, Info).Origin +
            new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle()) * Size);
    }

    [Fact]
    public void Players_of_a_ring_share_their_deliveries()
    {
        var world = new EcsWorld(EcsSide.Server);
        var grid = new SpacialGrid(Info);
        var far = grid.GetChunkData(new ChunkCoord(10, 0, 0, 0));
        far.Add(world.CreateEntity(), world.Version);
        // Two join later than the others, all at distances 9 to 12.
        ChunkViewer[] viewers = [.. Enumerable.Range(0, 6).Select(i => new ChunkViewer { Chunk = new ChunkCoord(i % 3 - 1, 0, 0, 0) })];
        var visibility = new ChunkVisibility();
        for (var round = 0; round < 4; round++) visibility.Plan(grid, viewers[..4], world.CloseVersion());
        for (var round = 0; round < 4; round++) visibility.Plan(grid, viewers, world.CloseVersion());

        var sent = 0;
        for (var round = 0; round < 8; round++)
        {
            far.Touch(world.Version);
            visibility.Plan(grid, viewers, world.CloseVersion());
            if (visibility.Deliveries.Count == 0) continue;
            Assert.Equal(viewers.Length, Assert.Single(visibility.Deliveries).Viewers);
            sent++;
        }

        Assert.Equal(2, sent);
    }

    private sealed class Player
    {
        public readonly ChunkViewer View = new();
        public readonly EcsWorld World = new(EcsSide.Client);
        public readonly Dictionary<EntityId, EntityId> Entities = [];
        public readonly Dictionary<ChunkCoord, List<EntityId>> Chunks = [];

        public void Receive(in ChunkDelivery delivery, ChunkUpdate update)
        {
            if (delivery.Seen == ChunkUpdate.NothingSeen) Chunks[delivery.Coord] = [];
            var members = Chunks[delivery.Coord];
            foreach (var entity in update.Removed.Concat(update.Moved)) Assert.True(members.Remove(Entities[entity]));
            foreach (var entity in update.Added)
            {
                if (!Entities.TryGetValue(entity, out var local)) Entities[entity] = local = World.CreateEntity();
                members.Add(local);
            }

            EntityColumns.Read(CollectionsMarshal.AsSpan(update.Components), World, CollectionsMarshal.AsSpan(members),
                ComponentSync.Clients, WireFrame.ForChunk(delivery.Coord, Info));
        }
    }
}
