using System.Collections.Concurrent;
using System.Numerics;
using Engine.Common.Core.Ecs;
using Xunit;

namespace Tests.Common.Ecs;

public sealed class EntityPageTests
{
    private const i32 Entities = 20_000;
    private readonly EcsWorld _world = new(EcsSide.Server);
    private readonly DenseStore<Position> _positions;
    private readonly DenseStore<Velocity> _velocities;
    private readonly List<EntityId> _ids = [];

    public EntityPageTests()
    {
        _positions = (DenseStore<Position>)_world.Store<Position>();
        _velocities = (DenseStore<Velocity>)_world.Store<Velocity>();
        var random = new Random(3);
        for (var i = 0; i < Entities; i++)
        {
            var id = _world.CreateEntity();
            _ids.Add(id);
            if (random.Next(4) > 0) _positions.Set(id, new Position(new Vector3(i, 0, 0)));
            if (random.Next(3) > 0) _velocities.Set(id, default);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pages_cover_exactly_what_the_query_finds(bool parallel)
    {
        var found = new ConcurrentBag<EntityId>();
        _world.Query(_positions, _velocities).ForEachPage((in EntityPage page) =>
        {
            foreach (var slot in page.Slots)
            {
                var id = page.Id(slot);
                Assert.Equal(_positions.Get(id), page.Read(_positions)[slot]);
                found.Add(id);
            }
        }, parallel);

        var expected = new List<EntityId>();
        foreach (var id in _world.Query(_positions, _velocities)) expected.Add(id);
        Assert.Equal(expected, found.OrderBy(id => id.Index));
    }

    [Fact]
    public void Marked_entities_and_no_others_count_as_changed()
    {
        var before = _world.CloseVersion();
        var (changedAt, revision) = (_positions.LastChanged, _positions.Revision);
        _world.Query(_positions, _velocities).ForEachPage((in EntityPage page) =>
        {
            for (var word = 0; word < EntityPage.Words; word++)
                page.MarkChanged(_positions, word, 0xF0F0_1234_5678_9ABCUL);
        });

        var expected = new List<EntityId>();
        foreach (var id in _world.Query(_positions, _velocities))
            if ((0xF0F0_1234_5678_9ABCUL >> (id.Index & 63) & 1) != 0) expected.Add(id);
        var changed = new List<EntityId>();
        foreach (var id in _positions.ChangedSince(before)) changed.Add(id);
        Assert.Equal(expected, changed);
        Assert.True(_positions.LastChanged > changedAt && _positions.Revision != revision);

        var bits = new u64[(Entities + 1024) / 64];
        _world.Query(_positions).ForEachPage((in EntityPage page) =>
        {
            for (var word = 0; word < EntityPage.Words; word++)
                if (page.ChangedSince(_positions, word, before) is var since and not 0)
                    bits[page.Index * EntityPage.Words + word] = since;
        });
        Assert.Equal(expected.Select(id => id.Index),
            Enumerable.Range(0, bits.Length * 64).Where(index => (bits[index >> 6] >> (index & 63) & 1) != 0));
    }

    [Fact]
    public void A_pass_without_marks_changes_nothing()
    {
        var (changedAt, revision) = (_positions.LastChanged, _positions.Revision);
        _world.CloseVersion();
        _world.Query(_positions).ForEachPage((in EntityPage page) => page.Read(_positions));
        Assert.Equal((changedAt, revision), (_positions.LastChanged, _positions.Revision));
    }

    [Fact]
    public void The_world_refuses_changes_around_the_page()
    {
        var (with, without) = (_ids.First(_positions.Has), _ids.First(id => !_positions.Has(id)));
        Action[] changes =
        [
            () => _world.CreateEntity(), () => _world.DeleteEntity(with), _world.ClearAllEntities,
            () => _positions.Set(with, default), () => _positions.Set(without, default),
            () => _positions.Edit(with), () => _positions.Remove(with), () => _world.Store<Frozen>(),
            () => _world.Query(_positions).ForEachPage((in EntityPage _) => { }),
        ];
        _world.Query(_positions).ForEachPage((in EntityPage page) =>
        {
            foreach (var change in changes) Assert.Throws<InvalidOperationException>(change);
        });

        Assert.Equal(Entities, _world.EntityCount);
        _positions.Set(without, default); // and allows them again afterwards
        Assert.True(_world.DeleteEntity(with));
    }

    [Fact]
    public void Queued_changes_run_after_the_pass_in_the_same_order_every_time()
    {
        var caller = Environment.CurrentManagedThreadId;
        i32[]? first = null;
        for (var run = 0; run < 20; run++)
        {
            var order = new List<i32>();
            _world.Query(_positions).ForEachPage((in EntityPage page) =>
            {
                foreach (var slot in page.Slots)
                {
                    if (slot % 100 != 0) continue;
                    var id = page.Id(slot);
                    page.Later(world =>
                    {
                        Assert.Equal(caller, Environment.CurrentManagedThreadId);
                        Assert.Equal(id, world.IdAt(id.Index));
                        order.Add(id.Index);
                    });
                }
            });
            Assert.NotEmpty(order);
            Assert.Equal(first ??= [.. order], order);
        }
    }

    [Fact]
    public void Entities_can_be_created_and_deleted_later()
    {
        var expected = 0;
        foreach (var _ in _world.Query(_velocities)) expected++;
        _world.Query(_velocities).ForEachPage((in EntityPage page) =>
        {
            foreach (var slot in page.Slots)
            {
                var id = page.Id(slot);
                page.Later(world =>
                {
                    world.DeleteEntity(id);
                    world.Store<Frozen>().Set(world.CreateEntity(), default);
                });
            }
        });

        Assert.Equal(Entities, _world.EntityCount);
        foreach (var _ in _world.Query(_velocities)) Assert.Fail("all of them were deleted");
        var frozen = 0;
        foreach (var _ in _world.Query(_world.Store<Frozen>())) frozen++;
        Assert.Equal(expected, frozen);
    }

    [Fact]
    public void A_failing_job_reaches_the_caller_and_drops_queued_changes()
    {
        var count = _world.EntityCount;
        Assert.Throws<AggregateException>(() => _world.Query(_positions).ForEachPage((in EntityPage page) =>
        {
            page.Later(world => world.CreateEntity());
            if (page.Index == 7) throw new InvalidDataException();
        }));
        _world.Query(_positions).ForEachPage((in EntityPage _) => { });
        Assert.Equal(count, _world.EntityCount);
        _world.CreateEntity();
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    public void Lanes_load_and_store_every_field(i32 stride)
    {
        var count = Vector<f32>.Count;
        f32[] fields = [.. Enumerable.Range(0, stride * count).Select(i => (f32)i)];
        Lanes.Load(fields, stride, out var x, out var y, out var z, out var w);
        for (var lane = 0; lane < count; lane++)
            Assert.Equal(new Vector4(0, 1, 2, 3) + new Vector4(lane * stride), new Vector4(x[lane], y[lane], z[lane], w[lane]));

        var stored = new f32[4 * count];
        Lanes.Store(stored, x, y, z, w);
        Assert.Equal(Enumerable.Range(0, 4 * count).Select(i => (f32)(i / 4 * stride + i % 4)), stored);
    }

    [Fact]
    public void Lane_masks_and_bits_are_inverse()
    {
        var random = new Random(9);
        for (var run = 0; run < 100; run++)
        {
            var (bits, back) = ((u64)random.NextInt64(i64.MinValue, i64.MaxValue), 0UL);
            for (var lane = 0; lane < 64; lane += Vector<i32>.Count) back |= Lanes.Bits(Lanes.Mask(bits, lane), lane);
            Assert.Equal(bits, back);
        }
    }

    [Fact]
    public void Wire_formats_round_each_field_like_the_scalar_formula()
    {
        var random = new Random(4);
        var frame = new WireFrame(new Vector3(-64, 32, 0), new Vector3(32, 16, 32), 0);
        for (var run = 0; run < 100_000; run++)
        {
            // Also outside the frame, which it reaches half its size past, and beyond that, which clamps.
            var position = frame.Origin + (new Vector3(Next(), Next(), Next()) * 2.2f - new Vector3(0.6f)) * frame.Size;
            var local = Vector3.Clamp((position - frame.Origin) / frame.Size * 0.5f + new Vector3(0.25f), Vector3.Zero,
                Vector3.One) * u16.MaxValue;
            Assert.Equal(new PositionWire(Round(local.X), Round(local.Y), Round(local.Z)),
                PositionWire.Encode(new Position(position), frame));

            var rotation = new Quaternion(Next(), Next(), Next(), Next());
            var unit = Quaternion.Normalize(rotation);
            Assert.Equal(new RotationWire(Pack(unit.X), Pack(unit.Y), Pack(unit.Z), Pack(unit.W)),
                RotationWire.Encode(new Rotation(rotation), frame));
        }

        f32 Next() => random.NextSingle() * 2 - 1;
        static u16 Round(f32 value) => (u16)MathF.Round(value);
        static u16 Pack(f32 value) => Round((Math.Clamp(value, -1, 1) + 1) * 0.5f * u16.MaxValue);
    }
}
