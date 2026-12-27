namespace Engine.Client.Renderer.Resources;

/// <summary>
/// Hands out ranges of <c>[0, Capacity)</c>: first fit over a list of free ranges, which merge with their neighbours
/// when a range comes back. Only does the bookkeeping; the caller owns whatever the ranges index.
/// </summary>
internal sealed class RangeAllocator(u32 capacity)
{
    // Sorted by offset; never empty ranges, never two that touch.
    private readonly List<(u32 Offset, u32 Count)> _free = capacity == 0 ? [] : [(0, capacity)];

    public u32 Capacity { get; private set; } = capacity;

    /// <summary>The elements handed out.</summary>
    public u32 Used { get; private set; }

    /// <summary>Takes <paramref name="count"/> (at least 1) elements, or returns false when no free range is long enough.</summary>
    public bool TryAllocate(u32 count, out u32 offset)
    {
        ArgumentOutOfRangeException.ThrowIfZero(count);
        for (var i = 0; i < _free.Count; i++)
        {
            var range = _free[i];
            if (range.Count < count) continue;
            offset = range.Offset;
            if (range.Count == count) _free.RemoveAt(i);
            else _free[i] = (range.Offset + count, range.Count - count);
            Used += count;
            return true;
        }

        offset = 0;
        return false;
    }

    /// <summary>Returns a range exactly as <see cref="TryAllocate"/> handed it out.</summary>
    public void Free(u32 offset, u32 count)
    {
        Used -= count;
        Release(offset, count);
    }

    /// <summary>Adds free space at the end.</summary>
    public void Grow(u32 newCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(newCapacity, Capacity);
        var (end, added) = (Capacity, newCapacity - Capacity);
        Capacity = newCapacity;
        Release(end, added);
    }

    private void Release(u32 offset, u32 count)
    {
        var next = 0;
        while (next < _free.Count && _free[next].Offset < offset) next++;

        var overlapsPrevious = next > 0 && _free[next - 1].Offset + _free[next - 1].Count > offset;
        var overlapsNext = next < _free.Count && offset + count > _free[next].Offset;
        if (overlapsPrevious || overlapsNext)
            throw new InvalidOperationException($"Range {offset}+{count} is already free.");

        if (next < _free.Count && offset + count == _free[next].Offset)
        {
            count += _free[next].Count;
            _free.RemoveAt(next);
        }

        if (next > 0 && _free[next - 1].Offset + _free[next - 1].Count == offset)
            _free[next - 1] = (_free[next - 1].Offset, _free[next - 1].Count + count);
        else
            _free.Insert(next, (offset, count));
    }
}
