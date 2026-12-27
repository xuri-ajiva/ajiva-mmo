using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;
using Xunit;

namespace Tests.Common.Ecs;

public sealed class EntitySlotsTests
{
    private static readonly EntityGroup First = new(new ChunkCoord(0, 0, 0, 0), 1);
    private static readonly EntityGroup Second = new(new ChunkCoord(1, 0, 0, 0), 1);
    private readonly EntitySlots _slots = new();

    [Fact]
    public void Groups_filled_in_turns_do_not_share_a_block()
    {
        var blocks = new Dictionary<i32, EntityGroup>();
        for (var i = 0; i < 1000; i++)
        {
            var group = i % 2 == 0 ? First : Second;
            var block = _slots.Allocate(group) >> EntitySlots.BlockShift;
            Assert.Equal(group, blocks.TryAdd(block, group) ? group : blocks[block]);
        }

        Assert.Equal(16, blocks.Count); // 500 per group, 64 per block, rounded up
    }

    [Fact]
    public void A_block_changes_hands_once_its_last_entity_is_gone()
    {
        i32[] slots = [.. Enumerable.Range(0, 200).Select(_ => _slots.Allocate(First))];
        var end = _slots.End;
        foreach (var slot in slots[1..]) _slots.Release(slot);

        Assert.NotEqual(slots[0] >> EntitySlots.BlockShift, _slots.Allocate(Second) >> EntitySlots.BlockShift);
        _slots.Release(slots[0]);
        for (var i = 0; i < 180; i++) Assert.InRange(_slots.Allocate(Second), 1, end - 1);
    }

    [Fact]
    public void Random_use_never_hands_out_a_taken_slot_or_grows_without_need()
    {
        var random = new Random(5);
        var taken = new Dictionary<i32, EntityGroup>();
        for (var step = 0; step < 200_000; step++)
        {
            // Grows to about 3000 slots, then shrinks, over and over.
            if (taken.Count == 0 || random.Next(100) < (step / 20_000 % 2 == 0 ? 60 : 40))
            {
                var group = new EntityGroup(new ChunkCoord(random.Next(20), 0, 0, 0), 1);
                var slot = _slots.Allocate(group);
                Assert.True(slot > 0 && taken.TryAdd(slot, group));
            }
            else
            {
                var slot = taken.Keys.ElementAt(random.Next(i32.Min(taken.Count, 50)));
                taken.Remove(slot);
                _slots.Release(slot);
            }

            if (step % 1000 != 0) continue;
            foreach (var block in taken.GroupBy(entry => entry.Key >> EntitySlots.BlockShift))
                Assert.Single(block.Select(entry => entry.Value).Distinct());
        }

        Assert.InRange(_slots.End, 1, 16_000);
    }

    [Fact]
    public void Sparse_neighbouring_chunks_share_a_group_and_crowded_ones_do_not()
    {
        ChunkCoord chunk = new(-1, 2, 5, 3), neighbour = new(-4, 0, 7, 3);
        Assert.Equal(EntityGroup.For(chunk, 0), EntityGroup.For(neighbour, 0));
        Assert.NotEqual(EntityGroup.For(chunk, 0), EntityGroup.For(chunk with { X = 0 }, 0));
        Assert.NotEqual(EntityGroup.For(chunk, 0), EntityGroup.For(chunk with { Level = 2 }, 0));
        Assert.NotEqual(EntityGroup.For(chunk, EntityGroup.CrowdedChunk),
            EntityGroup.For(neighbour, EntityGroup.CrowdedChunk));
    }
}
