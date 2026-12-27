using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;
using Xunit;

namespace Tests.Common.Ecs;

/// <summary>
/// The server side of chunk streaming without a network: chunk history plus <see cref="EntityColumns"/> must bring
/// every client to the server's state, however rarely it is served.
/// </summary>
public sealed class ChunkStreamingTests
{
    private static readonly SpacialGridInfo Info = new(new ChunkCoord(16, 16, 16, 1));
    private static readonly ChunkCoord[] Coords = [new(0, 0, 0, 0), new(1, 0, 0, 0), new(0, 0, 1, 0)];

    private sealed class Client(i32 interval)
    {
        public readonly i32 Interval = interval;
        public readonly EcsWorld World = new(EcsSide.Client);
        public readonly Dictionary<EntityId, EntityId> Entities = [];
        public readonly Dictionary<ChunkCoord, List<EntityId>> Chunks = [];
        public readonly Dictionary<ChunkCoord, u32> Seen = [];
        public i32 Loads;

        public void Receive(ChunkCoord coord, EcsWorld server, SpatialChunk chunk, u32 version)
        {
            var seen = Seen.GetValueOrDefault(coord);
            if (seen >= chunk.LastChanged) return;
            if (!chunk.RemembersSince(seen)) seen = 0;
            Seen[coord] = version;

            var known = chunk.MembersSince(seen);
            var components = new List<u8>();
            EntityColumns.WriteChanges(components, server, chunk.Entities, known, seen, ComponentSync.Clients,
                WireFrame.ForChunk(coord, Info));
            var left = new List<EntityId>();
            if (seen == 0)
            {
                Loads++;
                Chunks[coord] = [];
            }
            else
            {
                chunk.CollectLeft(seen, left);
            }

            var members = Chunks[coord];
            foreach (var entity in left) Assert.True(members.Remove(Entities[entity]), "left a chunk it wasn't in");
            foreach (var entity in chunk.Entities[known..])
            {
                if (!Entities.TryGetValue(entity, out var local)) Entities[entity] = local = World.CreateEntity();
                members.Add(local);
            }

            Assert.Empty(EntityColumns.Read(CollectionsMarshal.AsSpan(components), World,
                CollectionsMarshal.AsSpan(members), ComponentSync.Clients, WireFrame.ForChunk(coord, Info)));
        }
    }

    [Fact]
    public void Clients_served_at_any_pace_end_up_with_the_servers_state()
    {
        var random = new Random(11);
        var world = new EcsWorld(EcsSide.Server);
        var grid = new SpacialGrid(Info);
        var alive = new Dictionary<EntityId, ChunkCoord>();
        Client[] clients = [new(1), new(3), new(40), new(400)];

        for (var tick = 1; tick <= 1200; tick++)
        {
            for (var change = 0; change < 10; change++) Change();
            var version = world.CloseVersion();
            foreach (var client in clients)
            {
                if (tick % client.Interval != 0) continue;
                foreach (var coord in Coords) client.Receive(coord, world, grid.GetChunkData(coord), version);
            }
        }

        foreach (var client in clients)
        {
            foreach (var coord in Coords)
            {
                var members = grid.GetChunkData(coord).Entities.ToArray();
                Assert.Equal(members.Select(entity => client.Entities[entity]), client.Chunks[coord]);
                foreach (var entity in members) AssertSame(entity, client.Entities[entity], client.World, coord);
            }
        }

        Assert.Equal(Coords.Length, clients[0].Loads);
        Assert.True(clients[^1].Loads > Coords.Length, "the slowest client should have outrun the history once");

        void Change()
        {
            var version = world.Version;
            var roll = random.Next(100);
            if (alive.Count < 150 || roll < 15)
            {
                var entity = world.CreateEntity();
                var coord = Coords[random.Next(Coords.Length)];
                world.Store<Position>().Set(entity, RandomPosition(coord));
                alive[entity] = coord;
                grid.GetChunkData(coord).Add(entity, version);
                return;
            }

            var (chosen, at) = alive.ElementAt(random.Next(alive.Count));
            if (roll < 30)
            {
                grid.GetChunkData(at).Remove(chosen, version);
                world.DeleteEntity(chosen);
                alive.Remove(chosen);
            }
            else if (roll < 60)
            {
                var target = Coords[random.Next(Coords.Length)];
                world.Store<Position>().Set(chosen, RandomPosition(target));
                grid.MoveEntity(chosen, at, target, version);
                grid.GetChunkData(target).Touch(version);
                alive[chosen] = target;
            }
            else
            {
                if (roll < 75) world.Store<Health>().Set(chosen, new Health { Current = random.Next() });
                else if (roll < 85) world.Store<Health>().Remove(chosen);
                else if (roll < 95) world.Store<Frozen>().Set(chosen, default);
                else world.Store<Frozen>().Remove(chosen);
                grid.GetChunkData(at).Touch(version);
            }
        }

        Position RandomPosition(ChunkCoord coord) => new(WireFrame.ForChunk(coord, Info).Origin +
            new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle()) * 16);

        void AssertSame(EntityId entity, EntityId copy, EcsWorld client, ChunkCoord coord)
        {
            var frame = WireFrame.ForChunk(coord, Info);
            Assert.Equal(PositionWire.Encode(world.Store<Position>().Get(entity), frame).Decode(frame),
                client.Store<Position>().Get(copy));
            Assert.Equal(world.Store<Health>().TryGet(entity, out var health),
                client.Store<Health>().TryGet(copy, out var received));
            Assert.Equal(health, received);
            Assert.Equal(world.Store<Frozen>().Has(entity), client.Store<Frozen>().Has(copy));
        }
    }

    [Fact]
    public void An_entity_that_leaves_and_returns_is_reported_as_both()
    {
        var world = new EcsWorld(EcsSide.Server);
        var chunk = new SpatialChunk();
        EntityId[] entities = [world.CreateEntity(), world.CreateEntity(), world.CreateEntity()];
        foreach (var entity in entities) chunk.Add(entity, 1);
        chunk.Remove(entities[0], 2);
        chunk.Add(entities[0], 2);
        var visitor = world.CreateEntity();
        chunk.Add(visitor, 2);
        chunk.Remove(visitor, 2);

        var left = new List<EntityId>();
        chunk.CollectLeft(1, left);
        Assert.Equal([entities[0]], left);
        Assert.Equal(2, chunk.MembersSince(1));
        Assert.Equal([entities[1], entities[2], entities[0]], chunk.Entities.ToArray());
    }
}
