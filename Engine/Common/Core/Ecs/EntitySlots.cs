using System.Numerics;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Interception;

namespace Engine.Common.Core.Ecs;

/// <summary>
/// Entities that should be neighbours in memory, because they are mostly handled together: those of one chunk, or of a
/// region of sparse chunks. Only a hint for where a new entity goes; it stays there when it moves to another chunk.
/// </summary>
/// <param name="Corner">The region's lowest chunk divided by <paramref name="Size"/>.</param>
/// <param name="Size">Chunks per axis; 0 for <c>default</c>, the group of entities created without one.</param>
public readonly record struct EntityGroup(ChunkCoord Corner, i32 Size)
{
    /// <summary>A chunk with at least this many entities gets memory of its own, which it then fills half or better.</summary>
    public const i32 CrowdedChunk = EntitySlots.BlockSize / 2;

    private const i32 RegionShift = 2;

    /// <summary>The group for a new entity in <paramref name="chunk"/>, which has <paramref name="entities"/> so far.</summary>
    public static EntityGroup For(ChunkCoord chunk, i32 entities) => entities >= CrowdedChunk
        ? new EntityGroup(chunk, 1)
        : new EntityGroup(chunk with
        {
            X = chunk.X >> RegionShift, Y = chunk.Y >> RegionShift, Z = chunk.Z >> RegionShift,
        }, 1 << RegionShift);
}

/// <summary>
/// Hands out entity indices in blocks of 64, the unit in which stores keep presence bits. A block belongs to one
/// <see cref="EntityGroup"/> until its last entity is gone.
/// </summary>
[ExcludeFromInterception]
internal sealed class EntitySlots
{
    public const i32 BlockShift = 6;
    public const i32 BlockSize = 1 << BlockShift;

    private const i32 None = -1;

    private sealed class Group(EntityGroup key)
    {
        public readonly EntityGroup Key = key;

        /// <summary>Head of the list of blocks that have free slots, linked through <see cref="Block.Next"/>.</summary>
        public i32 Open = None;

        public i32 Blocks;
    }

    private struct Block
    {
        public Group? Owner;
        public u64 Used;
        public i32 Next, Previous;
    }

    private readonly Dictionary<EntityGroup, Group> _groups = [];
    private readonly Stack<i32> _empty = new();
    private Block[] _blocks = [new Block()];
    private i32 _blockCount;
    private Group? _latest;

    /// <summary>All indices handed out so far are below this.</summary>
    public i32 End => _blockCount << BlockShift;

    public i32 Allocate(EntityGroup key)
    {
        if (_latest is not { } group || group.Key != key)
        {
            if (!_groups.TryGetValue(key, out group)) _groups.Add(key, group = new Group(key));
            _latest = group;
        }

        if (group.Open == None) OpenBlock(group);
        var index = group.Open;
        ref var block = ref _blocks[index];
        var slot = BitOperations.TrailingZeroCount(~block.Used);
        block.Used |= 1UL << slot;
        if (block.Used == ~0UL) Unlink(group, index);
        return (index << BlockShift) + slot;
    }

    public void Release(i32 slot)
    {
        var index = slot >> BlockShift;
        ref var block = ref _blocks[index];
        var group = block.Owner!;
        if (block.Used == ~0UL) Link(group, index);
        block.Used &= ~(1UL << slot);
        if (block.Used != Reserved(index)) return;

        Unlink(group, index);
        block.Owner = null;
        _empty.Push(index);
        if (--group.Blocks > 0) return;
        _groups.Remove(group.Key);
        if (_latest == group) _latest = null;
    }

    /// <summary>Index 0 is never handed out, so that the default id matches no entity.</summary>
    private static u64 Reserved(i32 block) => block == 0 ? 1UL : 0;

    private void OpenBlock(Group group)
    {
        if (!_empty.TryPop(out var index))
        {
            index = _blockCount++;
            if (index == _blocks.Length) Array.Resize(ref _blocks, _blocks.Length * 2);
        }

        ref var block = ref _blocks[index];
        block.Owner = group;
        block.Used = Reserved(index);
        group.Blocks++;
        Link(group, index);
    }

    private void Link(Group group, i32 index)
    {
        ref var block = ref _blocks[index];
        block.Previous = None;
        block.Next = group.Open;
        if (block.Next != None) _blocks[block.Next].Previous = index;
        group.Open = index;
    }

    private void Unlink(Group group, i32 index)
    {
        ref var block = ref _blocks[index];
        if (block.Previous != None) _blocks[block.Previous].Next = block.Next;
        else group.Open = block.Next;
        if (block.Next != None) _blocks[block.Next].Previous = block.Previous;
    }
}
