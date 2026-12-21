using System.Numerics;
using Common.Assets;
using Common.Physics;

namespace Common.Ecs;

// Components that servers and clients share. Position, rotation and scale are separate because most entities that
// move don't change the other two, and each is only sent when it changes.

[EcsComponent(Storage = ComponentStorage.Dense, Sync = ComponentSync.Clients | ComponentSync.Workers,
    WireFormat = typeof(PositionWire))]
public partial struct Position(Vector3 value)
{
    public Vector3 Value = value;
    public i32 Level;
}

[EcsComponent(Storage = ComponentStorage.Dense, Sync = ComponentSync.Clients | ComponentSync.Workers,
    WireFormat = typeof(RotationWire))]
public partial struct Rotation(Quaternion value)
{
    public Quaternion Value = value;
}

[EcsComponent(Storage = ComponentStorage.Dense, Sync = ComponentSync.Clients | ComponentSync.Workers)]
public partial struct Scale
{
    public Vector3 Value;
}

/// <summary>Sent to clients too: they move bodies themselves between the server's corrections.</summary>
[EcsComponent(Storage = ComponentStorage.Dense, Sync = ComponentSync.Clients | ComponentSync.Workers)]
public partial struct Velocity
{
    public Vector3 Linear;
    public Vector3 Angular;
}

public enum ColliderShape : u8
{
    Box,
    Sphere,
    Capsule,
}

/// <summary>
/// Makes the entity a physics body. Physics then owns its <see cref="Position"/>, <see cref="Rotation"/> and
/// <see cref="Velocity"/>: it writes them while the body is awake, and an edit by anyone else moves the body (a teleport
/// or a new velocity). Changing this component rebuilds the body. Clients get it to simulate the body themselves.
/// </summary>
[EcsComponent(Sync = ComponentSync.Clients | ComponentSync.Workers)]
public partial struct RigidBody
{
    public BodyType Type;
    public ColliderShape Shape;

    /// <summary>
    /// In the entity's own units, multiplied by its <see cref="Scale"/>. Box: half extents. Sphere: X is the radius.
    /// Capsule: X is the radius, Y half the length of its axis (local Y) without the caps.
    /// </summary>
    public Vector3 Size;

    public SurfaceMaterial Material;
}

/// <summary>The body <see cref="EcsPhysics"/> made for the entity's <see cref="RigidBody"/>. Stays in this process.</summary>
[EcsComponent(Storage = ComponentStorage.Sparse)]
public partial struct PhysicsBody
{
    public BodyId Body;

    /// <summary>What the body was built from; it is rebuilt only when these change.</summary>
    public RigidBody Definition;

    public Vector3 Scale;

    /// <summary>
    /// Held still for the authority: a client's copy of a body the server put to sleep, static here until the server
    /// sends it moving (<see cref="EcsPhysics.HoldBodiesAtRest"/>).
    /// </summary>
    public bool Held;
}

[EcsComponent]
public partial struct PlayerInput
{
    public Vector3 MovementInput;
    public bool JumpPressed;
}

/// <summary>What an entity looks like: the client draws Mesh with Material, or the built-in placeholder cube without both.</summary>
[EcsComponent(Storage = ComponentStorage.Dense, Sync = ComponentSync.Clients | ComponentSync.Workers)]
public partial struct Renderable
{
    public AssetId Mesh;
    public AssetId Material;
}

[EcsComponent(Sync = ComponentSync.Clients | ComponentSync.Workers)]
public partial struct Health
{
    public i32 Current;
    public i32 Max;
}
