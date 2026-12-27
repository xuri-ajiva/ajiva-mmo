using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Engine.Interception;
using MemoryPack;

namespace Engine.Common.Core.Ecs;

/// <summary>
/// Stable id of a component type: FNV-1a (32 bit) of its UTF-8 full name, such as <c>Engine.Common.Core.Ecs.Position</c>, so every
/// process agrees on it without a registration order. Renaming or moving a component changes it, and data that stores
/// the old id has to be cooked again.
/// </summary>
[MemoryPackable]
public readonly partial record struct ComponentTypeId(u32 Value)
{
    public override string ToString() => Value.ToString("x8", CultureInfo.InvariantCulture);
}

/// <summary>Implemented by the generator on every struct with <see cref="EcsComponentAttribute"/>.</summary>
public interface IEcsComponent<TSelf> where TSelf : struct, IEcsComponent<TSelf>
{
    static abstract ComponentTypeId ComponentTypeId { get; }
}

/// <summary>
/// Everything code that doesn't know a component's type can do with it: create its store, read and write its values.
/// </summary>
/// <remarks>
/// An unmanaged component is stored and sent as its memory: the struct's layout, little-endian, padding included.
/// Changing its fields means cooking stored data again, unless they were added at the end (<see cref="GrewFromAttribute"/>). Other components go through their MemoryPack formatter.
/// </remarks>
public abstract class ComponentType
{
    private protected ComponentType(ComponentTypeId id, Type clrType, ComponentScope scope, ComponentStorage storage,
        ComponentSync sync, bool serializable)
    {
        Id = id;
        ClrType = clrType;
        Name = clrType.FullName!;
        Scope = scope;
        Storage = storage;
        Sync = sync;
        Serializable = serializable;
    }

    public ComponentTypeId Id { get; }

    /// <summary>The struct's full name, which <see cref="Id"/> is the hash of.</summary>
    public string Name { get; }

    public Type ClrType { get; }
    public ComponentScope Scope { get; }
    public ComponentStorage Storage { get; }
    public ComponentSync Sync { get; }

    /// <summary>False if the component can't leave its world: it holds references and isn't <c>[MemoryPackable]</c>.</summary>
    public bool Serializable { get; }

    /// <summary>Where worlds keep the type's store; assigned by <see cref="ComponentTypes"/> and never reused.</summary>
    internal i32 Index { get; set; } = -1;

    public bool ExistsOn(EcsSide side) =>
        (Scope & (side == EcsSide.Server ? ComponentScope.Server : ComponentScope.Client)) != 0;

    public override string ToString() => Name;

    internal abstract ComponentStore CreateStore(EcsWorld world);

    internal abstract void OnUnregistered();

    /// <summary>A boxed component as stored data, as prefabs hold it.</summary>
    public abstract u8[] ToData(object component);

    /// <summary>The boxed component that <see cref="ToData"/> stored.</summary>
    /// <exception cref="InvalidDataException">The data isn't this component.</exception>
    public abstract object FromData(ReadOnlySpan<u8> data);

    /// <summary>Sets the component on an entity from stored data.</summary>
    /// <inheritdoc cref="FromData"/>
    public abstract void Set(EcsWorld world, EntityId entity, ReadOnlySpan<u8> data);

    /// <summary>The entity's component, boxed, or null if it has none.</summary>
    public abstract object? Get(EcsWorld world, EntityId entity);

    /// <summary>Bytes of one value as <paramref name="audience"/> gets it, or 0 if every value has its own length.</summary>
    internal abstract i32 ValueSize(ComponentSync audience);

    /// <summary>Appends the values of the members in <paramref name="mask"/>, which all have the component.</summary>
    internal abstract void WriteValues(List<u8> output, ComponentStore store, ReadOnlySpan<EntityId> members,
        ReadOnlySpan<u8> mask, i32 count, ComponentSync audience, in WireFrame frame);

    /// <summary>
    /// Sets the values that <see cref="WriteValues"/> wrote. A value equal to the one the entity has is not a change,
    /// and members that don't exist are skipped.
    /// </summary>
    internal abstract void ReadValues(ReadOnlySpan<u8> values, ComponentStore store, ReadOnlySpan<EntityId> members,
        ReadOnlySpan<u8> mask, i32 count, ComponentSync audience, in WireFrame frame);
}

/// <summary>A component that clients get as its memory, or that they don't get. Created by generated code.</summary>
[ExcludeFromInterception]
public class ComponentType<T>(ComponentScope scope, ComponentStorage storage, ComponentSync sync, bool serializable)
    : ComponentType(T.ComponentTypeId, typeof(T), scope, storage, sync, serializable)
    where T : struct, IEcsComponent<T>
{
    /// <summary>Set while the type is registered, so looking a type up by <typeparamref name="T"/> is a field read.</summary>
    internal static ComponentType<T>? Registered;

    /// <summary>See <see cref="GrewFromAttribute"/>; -1 if the component never grew.</summary>
    private static readonly i32 GrewFrom = typeof(T).GetCustomAttribute<GrewFromAttribute>()?.Bytes ?? -1;

    internal override ComponentStore CreateStore(EcsWorld world) => Storage switch
    {
        ComponentStorage.Dense => new DenseStore<T>(world, this),
        ComponentStorage.Sparse => new SparseStore<T>(world, this),
        ComponentStorage.Tag => new TagStore<T>(world, this),
        _ => throw new InvalidOperationException($"{Name} has the unknown storage {Storage}."),
    };

    internal override void OnUnregistered() => Registered = null;

    public override u8[] ToData(object component) => ToData((T)component);

    public u8[] ToData(in T component)
    {
        if (!Serializable) throw new NotSupportedException($"{Name} can't be stored; it isn't [MemoryPackable].");
        return RuntimeHelpers.IsReferenceOrContainsReferences<T>()
            ? MemoryPackSerializer.Serialize(component)
            : MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in component)).ToArray();
    }

    public override object FromData(ReadOnlySpan<u8> data) => Read(data);

    public override void Set(EcsWorld world, EntityId entity, ReadOnlySpan<u8> data) =>
        ((ComponentStore<T>)world.Store(this)).Set(entity, Read(data));

    public override object? Get(EcsWorld world, EntityId entity) =>
        world.FindStore(this) is ComponentStore<T> store && store.TryGet(entity, out var component) ? component : null;

    /// <inheritdoc cref="FromData"/>
    [UnconditionalSuppressMessage("Trimming", "IL2091",
        Justification = "Generated code registers the MemoryPack formatter of T, so it isn't looked up by reflection.")]
    public T Read(ReadOnlySpan<u8> data)
    {
        if (!Serializable) throw new NotSupportedException($"{Name} can't be stored; it isn't [MemoryPackable].");
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            try
            {
                return MemoryPackSerializer.Deserialize<T>(data);
            }
            catch (MemoryPackSerializationException e)
            {
                throw new InvalidDataException($"The data is not a {Name}: {e.Message}", e);
            }
        }

        if (data.Length == GrewFrom)
        {
            T grown = default;
            data.CopyTo(MemoryMarshal.AsBytes(new Span<T>(ref grown)));
            return grown;
        }

        if (data.Length != Unsafe.SizeOf<T>())
            throw new InvalidDataException(
                $"A stored {Name} has {data.Length} bytes; the component has {Unsafe.SizeOf<T>()}.");
        return MemoryMarshal.Read<T>(data);
    }

    internal override i32 ValueSize(ComponentSync audience) =>
        Storage == ComponentStorage.Tag || RuntimeHelpers.IsReferenceOrContainsReferences<T>()
            ? 0
            : Unsafe.SizeOf<T>();

    internal override void WriteValues(List<u8> output, ComponentStore store, ReadOnlySpan<EntityId> members,
        ReadOnlySpan<u8> mask, i32 count, ComponentSync audience, in WireFrame frame)
    {
        if (Storage == ComponentStorage.Tag) return;
        if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            WriteFixed<AsIs>(output, store, members, mask, count, frame);
            return;
        }

        var source = (ComponentStore<T>)store;
        foreach (var member in new MaskedMembers(mask))
        {
            var value = MemoryPackSerializer.Serialize(source.Slot(members[member].Index));
            var target = EntityColumns.Append(output, sizeof(i32) + value.Length);
            MemoryMarshal.Write(target, value.Length);
            value.CopyTo(target[sizeof(i32)..]);
        }
    }

    internal override void ReadValues(ReadOnlySpan<u8> values, ComponentStore store, ReadOnlySpan<EntityId> members,
        ReadOnlySpan<u8> mask, i32 count, ComponentSync audience, in WireFrame frame)
    {
        if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && Storage != ComponentStorage.Tag)
        {
            ReadFixed<AsIs>(values, store, members, mask, count, frame);
            return;
        }

        var target = (ComponentStore<T>)store;
        foreach (var member in new MaskedMembers(mask))
        {
            T value = default;
            if (Storage != ComponentStorage.Tag)
            {
                if (values.Length < sizeof(i32) || MemoryMarshal.Read<i32>(values) is var length && 
                    (u32)length > (u32)(values.Length - sizeof(i32)))
                    throw new InvalidDataException($"The {Name} column ends in the middle of a value.");
                value = Read(values.Slice(sizeof(i32), length));
                values = values[(sizeof(i32) + length)..];
            }
            else if (target.Has(members[member]))
            {
                continue;
            }

            if (store.World.IsAlive(members[member])) target.Set(members[member], value);
        }
    }

    private protected static void WriteFixed<TWire>(List<u8> output, ComponentStore store,
        ReadOnlySpan<EntityId> members, ReadOnlySpan<u8> mask, i32 count, in WireFrame frame)
        where TWire : struct, IWireFormat<TWire, T>
    {
        var source = (ComponentStore<T>)store;
        var target = MemoryMarshal.Cast<u8, TWire>(EntityColumns.Append(output, count * Unsafe.SizeOf<TWire>()));
        var next = 0;
        foreach (var member in new MaskedMembers(mask))
            target[next++] = TWire.Encode(source.Slot(members[member].Index), frame);
    }

    private protected void ReadFixed<TWire>(ReadOnlySpan<u8> values, ComponentStore store,
        ReadOnlySpan<EntityId> members, ReadOnlySpan<u8> mask, i32 count, in WireFrame frame)
        where TWire : struct, IWireFormat<TWire, T>
    {
        if (values.Length != count * Unsafe.SizeOf<TWire>())
            throw new InvalidDataException(
                $"The {Name} column has {values.Length} bytes for {count} values of {Unsafe.SizeOf<TWire>()}.");
        var target = (ComponentStore<T>)store;
        var source = MemoryMarshal.Cast<u8, TWire>(values);
        var next = 0;
        foreach (var member in new MaskedMembers(mask))
        {
            var value = source[next++].Decode(frame);
            var entity = members[member];
            if (!store.World.IsAlive(entity)) continue;
            if (store.HasSlot(entity.Index) && SameBytes(target.Slot(entity.Index), value)) continue;
            target.Set(entity, value);
        }
    }

    private static bool SameBytes(in T left, in T right) =>
        MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in left))
            .SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in right)));

    /// <summary>The component's own memory as its wire format.</summary>
    private readonly struct AsIs(T value) : IWireFormat<AsIs, T>
    {
        private readonly T _value = value;

        public static AsIs Encode(in T value, in WireFrame frame) => new(value);
        public T Decode(in WireFrame frame) => _value;
    }
}

/// <summary>A component that clients get as <typeparamref name="TWire"/>. Created by generated code.</summary>
[ExcludeFromInterception]
public sealed class ComponentType<T, TWire>(ComponentScope scope, ComponentStorage storage, ComponentSync sync,
    bool serializable) : ComponentType<T>(scope, storage, sync, serializable)
    where T : struct, IEcsComponent<T>
    where TWire : unmanaged, IWireFormat<TWire, T>
{
    internal override i32 ValueSize(ComponentSync audience) =>
        audience == ComponentSync.Clients ? Unsafe.SizeOf<TWire>() : base.ValueSize(audience);

    internal override void WriteValues(List<u8> output, ComponentStore store, ReadOnlySpan<EntityId> members,
        ReadOnlySpan<u8> mask, i32 count, ComponentSync audience, in WireFrame frame)
    {
        if (audience == ComponentSync.Clients) WriteFixed<TWire>(output, store, members, mask, count, frame);
        else base.WriteValues(output, store, members, mask, count, audience, frame);
    }

    internal override void ReadValues(ReadOnlySpan<u8> values, ComponentStore store, ReadOnlySpan<EntityId> members,
        ReadOnlySpan<u8> mask, i32 count, ComponentSync audience, in WireFrame frame)
    {
        if (audience == ComponentSync.Clients) ReadFixed<TWire>(values, store, members, mask, count, frame);
        else base.ReadValues(values, store, members, mask, count, audience, frame);
    }
}

/// <summary>The positions of the set bits in a member mask, lowest first.</summary>
[ExcludeFromInterception]
public ref struct MaskedMembers(ReadOnlySpan<u8> mask)
{
    private readonly ReadOnlySpan<u8> _mask = mask;
    private i32 _byte = -1;
    private u32 _bits;

    public readonly MaskedMembers GetEnumerator() => this;
    public i32 Current { get; private set; }

    public bool MoveNext()
    {
        while (_bits == 0)
        {
            if (++_byte >= _mask.Length) return false;
            _bits = _mask[_byte];
        }

        Current = (_byte << 3) + BitOperations.TrailingZeroCount(_bits);
        _bits &= _bits - 1;
        return true;
    }
}
