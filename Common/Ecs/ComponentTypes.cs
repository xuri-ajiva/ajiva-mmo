using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Ajiva.Ecs;
using MemoryPack;

namespace Common.Ecs;

/// <summary>
/// Stable id of an <c>[EcsComponent]</c> type: FNV-1a (32 bit) of its UTF-8 full name, such as
/// <c>Common.Ecs.Position</c>, so every process agrees on it without a registration order. Renaming or moving a
/// component changes it, and data that stores the old id has to be cooked again. The generator reports two components
/// with the same id as an error (ECS009).
/// </summary>
[MemoryPackable]
public readonly partial record struct ComponentTypeId(u32 Value)
{
    public override string ToString() => Value.ToString("x8", CultureInfo.InvariantCulture);
}

/// <summary>Implemented by the generator on every <c>[EcsComponent]</c> struct.</summary>
public interface IEcsComponent<TSelf> : IComponent where TSelf : struct, IEcsComponent<TSelf>
{
    static abstract ComponentTypeId ComponentTypeId { get; }
}

/// <summary>Reads a stored component and sets it on <paramref name="entity"/>.</summary>
public delegate void ComponentApply(IGameWorld world, EntityId entity, ReadOnlySpan<u8> data);

public enum EcsSide
{
    Server,
    Client,
}

/// <summary>A component type as the generator describes it.</summary>
/// <param name="Serialize">
/// Stores a boxed component as data. Null, like <paramref name="Apply"/>, when the component can't be stored: it
/// holds references and isn't <c>[MemoryPackable]</c>.
/// </param>
public sealed record ComponentType(
    ComponentTypeId Id,
    string Name,
    Type ClrType,
    bool OnServer,
    bool OnClient,
    Func<object, u8[]>? Serialize,
    ComponentApply? Apply)
{
    public bool ExistsOn(EcsSide side) => side == EcsSide.Server ? OnServer : OnClient;
}

/// <summary>Every <c>[EcsComponent]</c> in <c>Common</c>, by type id.</summary>
public static class ComponentTypes
{
    private static readonly FrozenDictionary<ComponentTypeId, ComponentType> ById =
        EcsComponentTable.All.ToFrozenDictionary(type => type.Id);

    public static IReadOnlyList<ComponentType> All => EcsComponentTable.All;

    public static ComponentType? Find(ComponentTypeId id) => ById.GetValueOrDefault(id);
}

/// <summary>
/// How components are stored in data. An unmanaged component is stored as its memory, like MemoryPack stores
/// unmanaged structs: the struct's layout, little-endian, padding included. Changing its fields means cooking the
/// data again. Other components go through their MemoryPack formatter.
/// </summary>
public static class ComponentSerializer
{
    public static u8[] Write<T>(in T value) where T : struct
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            return MemoryPackSerializer.Serialize(value);
        return MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in value)).ToArray();
    }

    public static T Read<T>(ReadOnlySpan<u8> data) where T : struct
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            return MemoryPackSerializer.Deserialize<T>(data);
        if (data.Length != Unsafe.SizeOf<T>())
            throw new InvalidDataException(
                $"A stored {typeof(T).Name} has {data.Length} bytes; the component has {Unsafe.SizeOf<T>()}.");
        return MemoryMarshal.Read<T>(data);
    }
}
