namespace Engine.Common.Core.Ecs;

/// <summary>
/// Makes a top-level <c>partial struct</c> a component. The generator gives it a <see cref="ComponentTypeId"/> and
/// registers it in <see cref="ComponentTypes"/> when its assembly loads; everything else is library code.
/// </summary>
/// <remarks>
/// A component lives in the project that uses it. One that prefabs name must be in a project the editor loads too.
/// </remarks>
[AttributeUsage(AttributeTargets.Struct)]
public sealed class EcsComponentAttribute : Attribute
{
    public ComponentScope Scope { get; init; } = ComponentScope.Shared;

    /// <summary>Ignored for a struct without fields, which is a tag and stored as one bit.</summary>
    public ComponentStorage Storage { get; init; } = ComponentStorage.Sparse;

    public ComponentSync Sync { get; init; } = ComponentSync.None;

    /// <summary>
    /// An <see cref="IWireFormat{TSelf,T}"/> that clients receive instead of the component's own memory. Workers and
    /// stored data always get the component itself.
    /// </summary>
    public Type? WireFormat { get; init; }
}

/// <summary>
/// The component had this many bytes before fields were added at its end. Stored data of that size, such as in prefabs
/// cooked back then, still reads; the new fields are zero. Any other size is refused, as without this.
/// </summary>
[AttributeUsage(AttributeTargets.Struct)]
public sealed class GrewFromAttribute(i32 bytes) : Attribute
{
    public i32 Bytes { get; } = bytes;
}

/// <summary>Which worlds can hold a component.</summary>
[Flags]
public enum ComponentScope : u8
{
    Server = 1,
    Client = 2,
    Shared = Server | Client,
}

public enum ComponentStorage : u8
{
    /// <summary>Packed values plus an index: for components few entities have.</summary>
    Sparse,

    /// <summary>One slot per entity, in pages: for components most entities have.</summary>
    Dense,

    /// <summary>No value, only whether an entity has it.</summary>
    Tag,
}

/// <summary>Who besides the owning world gets a component's values. Anything but <c>None</c> tracks changes.</summary>
[Flags]
public enum ComponentSync : u8
{
    None = 0,

    /// <summary>Streamed to the clients that see the entity.</summary>
    Clients = 1,

    /// <summary>Travels with the entity to other server workers.</summary>
    Workers = 2,
}
