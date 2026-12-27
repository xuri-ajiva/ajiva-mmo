using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;
using Xunit;

namespace Tests.Common.Ecs;

public sealed class EntityColumnsTests
{
    private static readonly WireFrame Frame =
        WireFrame.ForChunk(new ChunkCoord(-2, 0, 3, 1), new SpacialGridInfo(new ChunkCoord(32, 32, 32, 1)));

    private readonly EcsWorld _source = new(EcsSide.Server);
    private readonly EcsWorld _worker = new(EcsSide.Server);
    private readonly EcsWorld _client = new(EcsSide.Client);

    private static EntityId[] Create(EcsWorld world, i32 count) =>
        [.. Enumerable.Range(0, count).Select(_ => world.CreateEntity())];

    private u8[] Write(EntityId[] members, ComponentSync audience, i32 known = 0, u32 since = 0)
    {
        var output = new List<u8>();
        EntityColumns.WriteChanges(output, _source, members, known, since, audience, Frame);
        return [.. output];
    }

    private static IReadOnlyList<ComponentTypeId> Read(u8[] data, EcsWorld world, EntityId[] members,
        ComponentSync audience) => EntityColumns.Read(data, world, members, audience, Frame);

    [Fact]
    public void Workers_get_entities_exactly_as_they_are()
    {
        var entities = Create(_source, 20);
        for (var i = 0; i < entities.Length; i++)
        {
            _source.Store<Position>().Set(entities[i], new Position(new Vector3(i, 0.1f, 1e6f)) { Level = i });
            _source.Store<Velocity>().Set(entities[i], new Velocity { Linear = new Vector3(i) });
            if (i % 3 == 0) _source.Store<Health>().Set(entities[i], new Health { Current = i });
            if (i % 4 == 0) _source.Store<Frozen>().Set(entities[i], default);
            if (i % 5 == 0) _source.Store<Title>().Set(entities[i], new Title { Text = new string('x', i) });
        }

        _source.Store<LocalReference>().Set(entities[0], default);
        _worker.CreateEntity(); // ids differ between the worlds
        var copies = Create(_worker, 20);
        Assert.Empty(Read(Write(entities, ComponentSync.Workers), _worker, copies, ComponentSync.Workers));

        for (var i = 0; i < entities.Length; i++)
        {
            Assert.Equal(_source.Store<Position>().Get(entities[i]), _worker.Store<Position>().Get(copies[i]));
            Assert.Equal(_source.Store<Velocity>().Get(entities[i]), _worker.Store<Velocity>().Get(copies[i]));
            Assert.Equal(i % 3 == 0, _worker.Store<Health>().TryGet(copies[i], out var health));
            Assert.Equal(i % 3 == 0 ? i : 0, health.Current);
            Assert.Equal(i % 4 == 0, _worker.Store<Frozen>().Has(copies[i]));
            Assert.Equal(i % 5 == 0, _worker.Store<Title>().TryGet(copies[i], out var title));
            Assert.Equal(i % 5 == 0 ? new string('x', i) : null, title.Text);
        }

        Assert.Null(_worker.FindStore(ComponentTypes.Get<LocalReference>()));
    }

    [Fact]
    public void Clients_get_their_components_in_the_wire_format()
    {
        var entity = _source.CreateEntity();
        var position = new Position(new Vector3(-40.123f, 7.5f, 100.25f)) { Level = 1 };
        var rotation = Quaternion.CreateFromYawPitchRoll(1, 2, 3);
        _source.Store<Position>().Set(entity, position);
        _source.Store<Rotation>().Set(entity, new Rotation(rotation));
        _source.Store<DenseNumber>().Set(entity, new DenseNumber { Value = 7 }); // workers only
        var copy = _client.CreateEntity();
        Assert.Empty(Read(Write([entity], ComponentSync.Clients), _client, [copy], ComponentSync.Clients));

        var received = _client.Store<Position>().Get(copy);
        Assert.Equal(1, received.Level);
        Assert.True(Vector3.Distance(position.Value, received.Value) < 1e-3f, $"{received.Value}");
        Assert.True(MathF.Abs(Quaternion.Dot(rotation, _client.Store<Rotation>().Get(copy).Value)) > 0.99999f);
        Assert.Null(_client.FindStore(ComponentTypes.Get<DenseNumber>()));
    }

    [Fact]
    public void Only_changes_go_to_members_that_are_known()
    {
        var entities = Create(_source, 3);
        foreach (var entity in entities)
        {
            _source.Store<Health>().Set(entity, new Health { Current = 1 });
            _source.Store<Scale>().Set(entity, new Scale { Value = Vector3.One });
        }

        var copies = Create(_client, 3);
        Read(Write(entities, ComponentSync.Clients), _client, copies, ComponentSync.Clients);

        var seen = _source.CloseVersion();
        Assert.Equal(sizeof(i32), Write(entities, ComponentSync.Clients, 3, seen).Length);
        _source.Store<Health>().Edit(entities[1]).Current = 2;
        _source.Store<Scale>().Remove(entities[2]);
        entities = [.. entities, _source.CreateEntity()];
        _source.Store<Title>().Set(entities[3], new Title { Text = "new" });
        copies = [.. copies, _client.CreateEntity()];

        // Anything the client wasn't told about stays as it is there.
        _client.Store<Health>().Edit(copies[0]).Current = 99;
        Read(Write(entities, ComponentSync.Clients, 3, seen), _client, copies, ComponentSync.Clients);

        Assert.Equal([99, 2, 1], copies[..3].Select(copy => _client.Store<Health>().Get(copy).Current));
        Assert.Equal([true, true, false, false], copies.Select(_client.Store<Scale>().Has));
        Assert.Equal("new", _client.Store<Title>().Get(copies[3]).Text);
    }

    [Fact]
    public void A_value_that_is_already_there_is_not_a_change()
    {
        var entity = _source.CreateEntity();
        _source.Store<Renderable>().Set(entity, new Renderable { Mesh = AssetId.FromKey("mesh") });
        var copy = _client.CreateEntity();
        var data = Write([entity], ComponentSync.Clients);
        Read(data, _client, [copy], ComponentSync.Clients);
        var revision = _client.Store<Renderable>().Revision;
        Read(data, _client, [copy], ComponentSync.Clients);

        Assert.Equal(revision, _client.Store<Renderable>().Revision);
    }

    [Fact]
    public void A_component_the_reader_does_not_know_is_skipped()
    {
        var entity = _source.CreateEntity();
        _source.Store<Title>().Set(entity, new Title { Text = "unknown" });
        _source.Store<Health>().Set(entity, new Health { Current = 3 });
        var data = Write([entity], ComponentSync.Clients);
        var unknown = new ComponentTypeId(0xdeadbeef);
        var titleId = Title.ComponentTypeId.Value;
        var column = data.AsSpan().IndexOf(MemoryMarshal.AsBytes(new ReadOnlySpan<u32>(in titleId)));
        MemoryMarshal.Write(data.AsSpan(column), unknown.Value);

        var copy = _client.CreateEntity();
        Assert.Equal([unknown], Read(data, _client, [copy], ComponentSync.Clients));
        Assert.Equal(3, _client.Store<Health>().Get(copy).Current);
    }

    [Fact]
    public void Broken_data_is_reported_as_such()
    {
        var entities = Create(_source, 9);
        foreach (var entity in entities)
        {
            _source.Store<Title>().Set(entity, new Title { Text = "title" });
            _source.Store<Position>().Set(entity, new Position(Frame.Origin));
        }

        var data = Write(entities, ComponentSync.Clients);
        Assert.Throws<InvalidDataException>(
            () => Read(data, _client, Create(_client, 8), ComponentSync.Clients));

        var random = new Random(3);
        var copies = Create(_client, 9);
        for (var i = 0; i < 20_000; i++)
        {
            var broken = data[..random.Next(data.Length + 1)];
            if (broken.Length > 0) broken[random.Next(broken.Length)] = (u8)random.Next(256);
            try
            {
                Read(broken, _client, copies, ComponentSync.Clients);
            }
            catch (InvalidDataException)
            {
            }
        }
    }
}
