using System.Runtime.InteropServices;
using Engine.Interception;

namespace Engine.Common.Core.Ecs;

/// <summary>
/// Components of an ordered group of entities as bytes, one column per component type. Clients get chunks this way, and
/// workers whole entities. Which entities the group holds travels separately; both ends must list them in the same order.
/// </summary>
/// <remarks>
/// <code>
/// members: i32
/// per column:
///   type: u32 (ComponentTypeId)   kind: u8   value size: u16 (0: no values, or each has an i32 length)   bytes: i32
///   mask: one bit per member      values: one per set bit, or none for ColumnKind.Removed
/// </code>
/// A column names its type and length, so a reader skips components it doesn't know, for example because the sender
/// loaded an assembly the reader doesn't have.
/// </remarks>
[ExcludeFromInterception]
public static class EntityColumns
{
    private const i32 HeaderBytes = sizeof(u32) + sizeof(u8) + sizeof(u16) + sizeof(i32);
    private const i32 StackMaskBytes = 256;

    private enum ColumnKind : u8
    {
        /// <summary>The masked members have these values.</summary>
        Set,

        /// <summary>The masked members no longer have the component.</summary>
        Removed,
    }

    /// <summary>Appends all components of <paramref name="members"/> that <paramref name="audience"/> gets.</summary>
    /// <inheritdoc cref="WriteChanges"/>
    public static void Write(List<u8> output, EcsWorld world, ReadOnlySpan<EntityId> members, ComponentSync audience,
        in WireFrame frame = default) => WriteChanges(output, world, members, 0, 0, audience, frame);

    /// <summary>
    /// Appends what changed after <paramref name="since"/> for the first <paramref name="known"/> members, which the
    /// reader already has, and everything for the rest.
    /// </summary>
    /// <param name="audience">One flag: who reads this. Decides which components go out and in which format.</param>
    /// <param name="frame">What <see cref="IWireFormat{TSelf,T}"/>s are relative to; the reader needs the same.</param>
    public static void WriteChanges(List<u8> output, EcsWorld world, ReadOnlySpan<EntityId> members, i32 known,
        u32 since, ComponentSync audience, in WireFrame frame = default)
    {
        MemoryMarshal.Write(Append(output, sizeof(i32)), members.Length);
        var maskBytes = (members.Length + 7) / 8;
        Span<u8> set = maskBytes <= StackMaskBytes ? stackalloc u8[StackMaskBytes] : new u8[maskBytes];
        Span<u8> removed = maskBytes <= StackMaskBytes ? stackalloc u8[StackMaskBytes] : new u8[maskBytes];
        set = set[..maskBytes];
        removed = removed[..maskBytes];

        foreach (var store in world.Stores)
        {
            if ((store.Type.Sync & audience) == 0) continue;
            if (known == members.Length && store.LastChanged <= since) continue;

            set.Clear();
            removed.Clear();
            var (setCount, removedCount) = (0, 0);
            for (var i = 0; i < members.Length; i++)
            {
                var version = store.SlotVersion(members[i].Index);
                if (i < known && version <= since) continue;
                if (store.Has(members[i]))
                {
                    set[i >> 3] |= (u8)(1 << (i & 7));
                    setCount++;
                }
                else if (version != 0)
                {
                    // Also for new members: the reader may still have the entity from another group.
                    removed[i >> 3] |= (u8)(1 << (i & 7));
                    removedCount++;
                }
            }

            if (setCount > 0)
            {
                var start = BeginColumn(output, store.Type, ColumnKind.Set, store.Type.ValueSize(audience), set);
                store.Type.WriteValues(output, store, members, set, setCount, audience, frame);
                EndColumn(output, start);
            }

            if (removedCount > 0)
                EndColumn(output, BeginColumn(output, store.Type, ColumnKind.Removed, 0, removed));
        }
    }

    /// <summary>
    /// Sets and removes components as written by <see cref="WriteChanges"/>. Values that are already there don't count
    /// as changes.
    /// </summary>
    /// <param name="members">The same entities in the writer's order, as this world's ids. Ones that don't exist are skipped.</param>
    /// <returns>The component types that were skipped because this process doesn't know them.</returns>
    /// <exception cref="InvalidDataException">
    /// The data is for another number of members, is cut off, or a component's layout differs from this build's.
    /// Columns before the broken one have been applied.
    /// </exception>
    public static IReadOnlyList<ComponentTypeId> Read(ReadOnlySpan<u8> data, EcsWorld world,
        ReadOnlySpan<EntityId> members, ComponentSync audience, in WireFrame frame = default)
    {
        var count = MemoryMarshal.Read<i32>(Take(ref data, sizeof(i32)));
        if (count != members.Length)
            throw new InvalidDataException($"The columns are for {count} entities, not {members.Length}.");
        var maskBytes = (count + 7) / 8;

        List<ComponentTypeId>? unknown = null;
        while (data.Length > 0)
        {
            var id = new ComponentTypeId(MemoryMarshal.Read<u32>(Take(ref data, sizeof(u32))));
            var kind = (ColumnKind)Take(ref data, sizeof(u8))[0];
            var valueSize = MemoryMarshal.Read<u16>(Take(ref data, sizeof(u16)));
            var column = Take(ref data, MemoryMarshal.Read<i32>(Take(ref data, sizeof(i32))));
            if (ComponentTypes.Find(id) is not { } type || !type.ExistsOn(world.Side))
            {
                (unknown ??= []).Add(id);
                continue;
            }

            var mask = Take(ref column, maskBytes);
            if (count % 8 != 0 && mask[^1] >> count % 8 != 0)
                throw new InvalidDataException($"The {type.Name} column names entities beyond the {count} there are.");
            var store = world.Store(type);
            switch (kind)
            {
                case ColumnKind.Set:
                    if (valueSize != type.ValueSize(audience))
                        throw new InvalidDataException($"{type.Name} values have {valueSize} bytes, but " +
                                                       $"{type.ValueSize(audience)} in this build.");
                    store.Type.ReadValues(column, store, members, mask, CountBits(mask), audience, frame);
                    break;
                case ColumnKind.Removed:
                    foreach (var member in new MaskedMembers(mask)) store.Remove(members[member]);
                    break;
                default:
                    throw new InvalidDataException($"The {type.Name} column has the unknown kind {kind}.");
            }
        }

        return unknown ?? (IReadOnlyList<ComponentTypeId>)[];
    }

    /// <summary>Extends <paramref name="output"/> by <paramref name="bytes"/>, which the caller must all write.</summary>
    internal static Span<u8> Append(List<u8> output, i32 bytes)
    {
        var start = output.Count;
        CollectionsMarshal.SetCount(output, start + bytes);
        return CollectionsMarshal.AsSpan(output)[start..];
    }

    private static i32 BeginColumn(List<u8> output, ComponentType type, ColumnKind kind, i32 valueSize,
        ReadOnlySpan<u8> mask)
    {
        var header = Append(output, HeaderBytes);
        MemoryMarshal.Write(header, type.Id.Value);
        header[sizeof(u32)] = (u8)kind;
        MemoryMarshal.Write(header[(sizeof(u32) + sizeof(u8))..], checked((u16)valueSize));
        var start = output.Count;
        mask.CopyTo(Append(output, mask.Length));
        return start;
    }

    private static void EndColumn(List<u8> output, i32 start) =>
        MemoryMarshal.Write(CollectionsMarshal.AsSpan(output)[(start - sizeof(i32))..], output.Count - start);

    private static ReadOnlySpan<u8> Take(ref ReadOnlySpan<u8> data, i32 bytes)
    {
        if ((u32)bytes > (u32)data.Length)
            throw new InvalidDataException($"The columns are cut off: {bytes} bytes wanted, {data.Length} left.");
        var taken = data[..bytes];
        data = data[bytes..];
        return taken;
    }

    private static i32 CountBits(ReadOnlySpan<u8> mask)
    {
        var count = 0;
        foreach (var bits in mask) count += u8.PopCount(bits);
        return count;
    }
}
