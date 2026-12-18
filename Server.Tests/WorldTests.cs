using System.Diagnostics.Metrics;
using System.Numerics;
using System.Runtime.InteropServices;
using Common.Ecs;
using Common.SpacialPartitioning;
using Microsoft.Extensions.DependencyInjection;
using Server.Common.Core;
using Server.Systems;
using Xunit;

namespace Server.Tests;

public sealed class WorldTests
{
    private const i32 ChunkSize = 16;
    private const f32 Extent = 20 * ChunkSize;

    private static NServerEcs NewWorld()
    {
        var metrics = new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();
        var world = new NServerEcs(new ServerMetrics(metrics));
        world.Reset(new SpacialGridInfo(new ChunkCoord(ChunkSize, ChunkSize, ChunkSize, 1)));
        return world;
    }

    private static EntityId Spawn(NServerEcs world, Random random, f32 speed)
    {
        var at = new Vector3(random.NextSingle(), random.NextSingle() * 0.2f, random.NextSingle()) * Extent;
        var id = world.CreateEntity(world.GroupAt(at));
        world.Position.Set(id, new Position(at));
        world.Rotation.Set(id, new Rotation(Quaternion.Identity));
        if (random.Next(4) > 0)
        {
            world.Velocity.Set(id, new Velocity
            {
                Linear = Direction() * speed, Angular = random.Next(2) == 0 ? Vector3.Zero : Direction() * 3,
            });
        }

        world.Place(id);
        return id;

        Vector3 Direction() => new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle()) * 2 -
                               Vector3.One;
    }

    [Fact]
    public void Physics_on_lanes_does_what_it_does_for_one_entity()
    {
        var world = NewWorld();
        var random = new Random(7);
        var expected = new Dictionary<EntityId, (Position Position, Velocity Velocity, Rotation Rotation)>();
        for (var i = 0; i < 5000; i++)
        {
            var id = Spawn(world, random, 30);
            if (world.Velocity.Has(id))
                expected[id] = (world.Position.Get(id), world.Velocity.Get(id), world.Rotation.Get(id));
        }

        var still = new Dictionary<EntityId, Position>();
        foreach (var id in world.Query(world.Position).Without(world.Velocity)) still[id] = world.Position.Get(id);
        var physics = new SimplePhysicsSystem(world);
        for (var tick = 0; tick < 20; tick++)
        {
            physics.Step(0.1f);
            foreach (var (id, (position, velocity, rotation)) in expected.ToArray())
                expected[id] = Step(position, velocity, rotation, 0.1f);
        }

        foreach (var (id, (position, velocity, rotation)) in expected)
        {
            Assert.True(Vector3.Distance(position.Value, world.Position.Get(id).Value) < 1e-3f);
            Assert.True(Vector3.Distance(velocity.Linear, world.Velocity.Get(id).Linear) < 1e-3f);
            Assert.Equal(velocity.Angular, world.Velocity.Get(id).Angular);
            Assert.True((rotation.Value - world.Rotation.Get(id).Value).Length() < 1e-4f);
        }

        foreach (var (id, position) in still) Assert.Equal(position, world.Position.Get(id));
    }

    [Fact]
    public void Rotations_that_stay_do_not_count_as_changed()
    {
        var world = NewWorld();
        var random = new Random(8);
        for (var i = 0; i < 3000; i++) Spawn(world, random, 1);
        var before = world.CloseVersion();
        new SimplePhysicsSystem(world).Step(0.1f);

        var turned = new List<EntityId>();
        foreach (var id in world.Query(world.Velocity))
            if (world.Velocity.Get(id).Angular != Vector3.Zero) turned.Add(id);
        var changed = new List<EntityId>();
        foreach (var id in world.Rotation.ChangedSince(before)) changed.Add(id);
        Assert.Equal(turned, changed);
    }

    /// <summary>Scalar reference for one entity.</summary>
    private static (Position, Velocity, Rotation) Step(Position position, Velocity velocity, Rotation rotation,
        f32 deltaTime)
    {
        if (position.Value.Y < 1)
        {
            velocity.Linear.Y = -velocity.Linear.Y;
            position.Value.Y = 1;
        }
        else
        {
            velocity.Linear.Y -= 9.81f * deltaTime;
        }

        velocity.Linear.Y = Math.Clamp(velocity.Linear.Y, -20, 20);
        position.Value += velocity.Linear * deltaTime;
        if (velocity.Angular == Vector3.Zero) return (position, velocity, rotation);
        var turn = velocity.Angular * deltaTime;
        rotation.Value = Quaternion.Normalize(Quaternion.Concatenate(rotation.Value,
            Quaternion.CreateFromYawPitchRoll(turn.Y, turn.X, turn.Z)));
        return (position, velocity, rotation);
    }

    /// <summary>
    /// 20,000 entities rush through the chunks while others appear and vanish. Clients that are served at different
    /// paces, from several threads, must know exactly the members and positions the server has.
    /// </summary>
    [Fact]
    public void Clients_follow_many_entities_that_cross_chunks()
    {
        var world = NewWorld();
        var random = new Random(21);
        var alive = new List<EntityId>();
        for (var i = 0; i < 20_000; i++) alive.Add(Spawn(world, random, 60));
        var physics = new SimplePhysicsSystem(world);
        Client[] clients = [new(1), new(5), new(45)];
        var crossed = 0;

        for (var tick = 1; tick <= 90; tick++)
        {
            physics.Step(0.1f);
            for (var i = 0; i < 100; i++)
            {
                var index = random.Next(alive.Count);
                Assert.True(world.DeleteEntity(alive[index]));
                alive[index] = Spawn(world, random, 60);
            }

            var before = alive.Select(id => world.Spacial.Get(id).CurrentChunk).ToArray();
            var version = world.UpdateGrid();
            crossed += alive.Where((id, i) => world.Spacial.Get(id).CurrentChunk != before[i]).Count();
            foreach (var client in clients)
                if (tick % client.Interval == 0) client.Receive(world, version);
        }

        Assert.True(crossed > 100_000, $"only {crossed} crossings");
        var members = 0;
        foreach (var (coord, chunk) in world.Grid.Chunks)
        {
            members += chunk.Entities.Length;
            foreach (var id in chunk.Entities)
            {
                var position = world.Position.Get(id);
                Assert.Equal(coord, world.Grid.GetChunkCoord(position.Value, position.Level));
                Assert.Equal(coord, world.Spacial.Get(id).CurrentChunk);
            }

            foreach (var client in clients)
            {
                Assert.Equal(chunk.Entities.ToArray().Select(id => client.Entities[id]),
                    client.Chunks.GetValueOrDefault(coord, []));
                var frame = WireFrame.ForChunk(coord, world.Grid.GridInfo);
                foreach (var id in chunk.Entities)
                {
                    var copy = client.Entities[id];
                    Assert.Equal(PositionWire.Encode(world.Position.Get(id), frame).Decode(frame),
                        client.World.Store<Position>().Get(copy));
                    Assert.Equal(RotationWire.Encode(world.Rotation.Get(id), frame).Decode(frame),
                        client.World.Store<Rotation>().Get(copy));
                }
            }
        }

        Assert.Equal(alive.Count, members);
    }

    private sealed class Client(i32 interval)
    {
        public readonly i32 Interval = interval;
        public readonly EcsWorld World = new(EcsSide.Client);
        public readonly Dictionary<EntityId, EntityId> Entities = [];
        public readonly Dictionary<ChunkCoord, List<EntityId>> Chunks = [];
        private readonly Dictionary<ChunkCoord, u32> _seen = [];

        public void Receive(NServerEcs server, u32 version)
        {
            var calls = new List<(ChunkCoord Coord, SpatialChunk Chunk, u32 Seen, ChunkUpdate Update)>();
            foreach (var (coord, chunk) in server.Grid.Chunks)
            {
                var seen = _seen.GetValueOrDefault(coord, ChunkUpdate.NothingSeen);
                if (seen >= chunk.LastChanged) continue;
                if (!chunk.RemembersSince(seen)) seen = ChunkUpdate.NothingSeen;
                _seen[coord] = version;
                calls.Add((coord, chunk, seen, new ChunkUpdate()));
            }

            Func<EntityId, ChunkCoord> chunkOf = id => server.Spacial.Get(id).CurrentChunk;
            Parallel.ForEach(calls, call => call.Update.Build(server, server.Grid.GridInfo, call.Coord, call.Chunk, call.Seen, chunkOf));
            foreach (var (coord, _, seen, update) in calls)
            {
                if (seen == ChunkUpdate.NothingSeen) Chunks[coord] = [];
                var members = Chunks[coord];
                foreach (var entity in update.Removed.Concat(update.Moved)) Assert.True(members.Remove(Entities[entity]));
                for (var i = 0; i < update.Moved.Count; i++)
                    Assert.Contains(update.Moved[i], server.Grid.GetChunkData(update.MovedTo[i]).Entities.ToArray());
                foreach (var entity in update.Added)
                {
                    if (!Entities.TryGetValue(entity, out var local)) Entities[entity] = local = World.CreateEntity();
                    members.Add(local);
                }

                EntityColumns.Read(CollectionsMarshal.AsSpan(update.Components), World, CollectionsMarshal.AsSpan(members),
                    ComponentSync.Clients, WireFrame.ForChunk(coord, server.Grid.GridInfo));
            }
        }
    }
}
