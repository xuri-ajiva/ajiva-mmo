using System.Numerics;
using System.Runtime.InteropServices;
using Common.Ecs;
using Common.SpacialPartitioning;
using Server.Visibility;
using Xunit;

namespace Server.Tests;

public sealed class VisibilityTests
{
    private const i32 Size = 16;
    private static readonly SpacialGridInfo Info = new(new ChunkCoord(Size, Size, Size, 1));

    [Fact]
    public void Every_chunk_is_due_once_per_interval_and_near_ones_always()
    {
        for (var distance = 0; distance <= ChunkPacing.KeepRange; distance++)
        {
            var interval = ChunkPacing.Interval(distance);
            Assert.Equal(distance <= 4 ? 1 : distance <= 8 ? 2 : distance <= 12 ? 4 : ChunkPacing.MaxInterval, interval);
            for (var x = -9; x < 9; x++)
            {
                var chunk = new ChunkCoord(x, 2 * x - 3, 5 - x, 0);
                var due = Enumerable.Range(0, interval * 3)
                    .Count(round => ChunkPacing.IsDue(chunk, distance, u32.MaxValue - 5 + (u32)round));
                Assert.Equal(3, due);
            }
        }
    }

    [Fact]
    public void A_players_chunks_are_spread_evenly_over_the_rounds()
    {
        var perRound = new i32[ChunkPacing.MaxInterval];
        var at = new ChunkCoord(0, 0, 0, 0);
        for (var x = -ChunkPacing.LoadRange; x <= ChunkPacing.LoadRange; x++)
        for (var z = -ChunkPacing.LoadRange; z <= ChunkPacing.LoadRange; z++)
        for (var round = 0u; round < perRound.Length; round++)
        {
            var chunk = new ChunkCoord(x, 0, z, 0);
            var distance = chunk.PosDistanceTo(at);
            if (distance <= ChunkPacing.LoadRange && ChunkPacing.IsDue(chunk, distance, round)) perRound[round]++;
        }

        Assert.InRange(perRound.Max() - perRound.Min(), 0, perRound.Min() / 5);
    }

    /// <summary>
    /// Players run and jump through a world that changes everywhere. Each applies its deliveries like a client, and
    /// some are left out now and then, like congested ones. Once the world rests, all of them must have all of it.
    /// </summary>
    [Fact]
    public void Roaming_players_end_up_with_everything_in_range()
    {
        var random = new Random(17);
        var world = new EcsWorld(EcsSide.Server);
        var positions = (DenseStore<Position>)world.Store<Position>();
        var grid = new SpacialGrid(Info);
        var entities = new List<(EntityId Id, ChunkCoord Chunk)>();
        for (var i = 0; i < 4000; i++) Spawn();
        Player[] players = [.. Enumerable.Range(0, 60).Select(_ => new Player { View = { Chunk = RandomChunk() } })];
        var visibility = new ChunkVisibility();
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

            Serve([.. players.Where(_ => random.Next(10) > 0)]);
        }

        for (var round = 0; round < ChunkPacing.MaxInterval; round++) Serve(players);
        Serve(players);
        Assert.Empty(visibility.Deliveries);
        Assert.True(deliveries > 10_000);

        foreach (var player in players)
        {
            var at = player.View.Chunk;
            Assert.Equal(player.View.Seen.Keys.ToHashSet(), player.Chunks.Keys.ToHashSet());
            Assert.All(player.Chunks.Keys, coord => Assert.InRange(coord.PosDistanceTo(at), 0, ChunkPacing.KeepRange));
            foreach (var (coord, chunk) in grid.Chunks)
            {
                if (player.Chunks.TryGetValue(coord, out var members))
                    Assert.Equal(chunk.Entities.ToArray().Select(id => player.Entities[id]), members);
                else
                    Assert.True(chunk.Entities.IsEmpty || coord.PosDistanceTo(at) > ChunkPacing.LoadRange);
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
