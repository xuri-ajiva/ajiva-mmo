using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Physics;

namespace Engine.Common.Core.Ecs;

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
[GrewFrom(24)] // Resting
public partial struct Velocity
{
    public Vector3 Linear;
    public Vector3 Angular;

    /// <summary>
    /// The authority's body is asleep, so clients hold it still (<see cref="EcsPhysics.HoldBodiesAtRest"/>). Not the same
    /// as zero velocity: a part that just came loose starts at rest and falls.
    /// </summary>
    public bool Resting;
}

public enum ColliderShape : u8
{
    Box,
    Sphere,
    Capsule,

    /// <summary>
    /// Pieces of a destructible that came loose (<see cref="LoosePart"/>): the shape comes from the structure, so
    /// <see cref="RigidBody.Size"/> is unused.
    /// </summary>
    Pieces,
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
    public CollisionLayer Layer;
}

/// <summary>The body <see cref="EcsPhysics"/> made for the entity's <see cref="RigidBody"/>. Stays in this process.</summary>
[EcsComponent(Storage = ComponentStorage.Sparse)]
public partial struct PhysicsBody
{
    public BodyId Body;

    /// <summary>What the body was built from; it is rebuilt only when these change.</summary>
    public RigidBody Definition;

    public Vector3 Scale;

    /// <summary>How this world moves the body; see <see cref="BodyMode"/>.</summary>
    public BodyMode Mode;
}

/// <summary>How a world that follows an authority moves its copy of a dynamic body; the authority always simulates.</summary>
public enum BodyMode : u8
{
    /// <summary>Dynamic, like the authority's.</summary>
    Simulated,

    /// <summary>
    /// Static where the authority has it: it put the body to sleep, until it sends it moving
    /// (<see cref="EcsPhysics.HoldBodiesAtRest"/>).
    /// </summary>
    Held,

    /// <summary>
    /// Kinematic, moving on along its last velocity from the authority: beyond <see cref="EcsPhysics.SimulationRadius"/>,
    /// where this world may lack what the body touches. Simulated bodies bump into it as into something pushed.
    /// </summary>
    Extrapolated,
}

/// <summary>What a <see cref="Destructible"/> is built from; both ends build the same pieces from it.</summary>
public enum DestructibleShape : u8
{
    /// <summary><see cref="StructureBuilders.BlockHouse"/> with <see cref="Destructible.Width"/>, Depth and Rows.</summary>
    BlockHouse,
}

/// <summary>
/// A structure that can be cut (P8, P9): convex pieces standing where the entity is, held by anchors. The server cuts
/// it and tells the clients that see it what it did (<see cref="Engine.Common.Core.Rpc.IWorldStream.StructureCut"/>); they cut their
/// copy the same way. Parts that come loose become entities of their own (<see cref="LoosePart"/>).
/// </summary>
[EcsComponent(Sync = ComponentSync.Clients | ComponentSync.Workers)]
public partial struct Destructible
{
    public DestructibleShape Shape;
    public u8 Width;
    public u8 Depth;
    public u8 Rows;
    public SurfaceMaterial Material;

    /// <summary>
    /// How many cuts the structure has had. A client whose copy has had fewer, such as one that just came to see it,
    /// asks for the pieces (<see cref="Engine.Common.Core.Rpc.IDestruction.RequestStructure"/>).
    /// </summary>
    public u32 Cuts;
}

/// <summary>
/// Pieces that came loose from a <see cref="Destructible"/> and move as one body. Its <see cref="RigidBody"/> has
/// <see cref="ColliderShape.Pieces"/>: the pieces are the structure's loose group <see cref="Group"/>, in the frame the
/// body had when it came loose.
/// </summary>
[EcsComponent(Sync = ComponentSync.Clients | ComponentSync.Workers)]
public partial struct LoosePart
{
    public NetEntId Structure;

    /// <summary>The structure's loose groups are counted from 0 in the order they came loose.</summary>
    public u16 Group;
}

[EcsComponent]
public partial struct PlayerInput
{
    public Vector3 MovementInput;
    public bool JumpPressed;
}

/// <summary>Whether something keeps light off what is behind it.</summary>
public enum ShadowCasting : u8
{
    On,

    /// <summary>Light passes, such as that of a lamp through its own shade.</summary>
    Off,
}

/// <summary>What an entity looks like: the client draws Mesh with Material, or the built-in placeholder cube without both.</summary>
[EcsComponent(Storage = ComponentStorage.Dense, Sync = ComponentSync.Clients | ComponentSync.Workers)]
[GrewFrom(32)] // Shadows
public partial struct Renderable
{
    public AssetId Mesh;
    public AssetId Material;
    public ShadowCasting Shadows;
}

[EcsComponent(Sync = ComponentSync.Clients | ComponentSync.Workers)]
public partial struct Health
{
    public i32 Current;
    public i32 Max;
}

/// <summary>Dynamic gameplay point light attached to an entity (torches, spells, glowing pickups).</summary>
[EcsComponent(Storage = ComponentStorage.Sparse, Sync = ComponentSync.Clients | ComponentSync.Workers)]
public partial struct PointLight
{
    public Vector3 Color;
    public f32 Intensity;
    public f32 Radius;
    public Vector3 Offset;
    public bool CastShadows;
}

public enum ParticleEffectKind : u8
{
    Sparks,
    Smoke,
    Fire,
    Magic,
    Fountain,
    Leaves,
    Fireworks,
    Explosion,
    LaserBeam,
    WallDebris,
}

public enum EmitterMode : u8
{
    /// <summary>Emits for as long as it is on.</summary>
    Continuous,

    /// <summary>One burst when it is activated.</summary>
    Once,

    Off,
}

/// <summary>
/// Emits particles where the entity is; only clients run it. It is activated when a client first gets the entity, and
/// again by every change to this component, such as from <see cref="EmitterMode.Off"/> to another mode.
/// </summary>
/// <remarks>
/// A client that comes to see the entity later activates it then. If <see cref="EmitterMode.Once"/> shows an event, such
/// as an explosion, turn it off or delete the entity once it is over.
/// </remarks>
[EcsComponent(Storage = ComponentStorage.Sparse, Sync = ComponentSync.Clients | ComponentSync.Workers)]
[GrewFrom(24)] // Rotation
public partial struct Emitter
{
    /// <summary>Sparks, laser beams and debris go along the emitter's up axis; the others go where they do in nature.</summary>
    public ParticleEffectKind Effect;

    public EmitterMode Mode;

    /// <summary>Seconds from being activated to the first particle.</summary>
    public f32 Delay;

    /// <summary>Size and amount; 0 is the same as 1. The entity's own <see cref="Ecs.Scale"/> doesn't count.</summary>
    public f32 Scale;

    /// <summary>From the entity's position, turned with it.</summary>
    public Vector3 Offset;

    /// <summary>Turns the emitter on its entity; all zeros, as it is where nothing sets it, turn nothing.</summary>
    public Quaternion Rotation;
}

/// <summary>Drives skeletal animation playback and optional cross-fade blending on an entity.</summary>
[EcsComponent(Storage = ComponentStorage.Sparse, Sync = ComponentSync.Clients | ComponentSync.Workers)]
public partial struct Animator
{
    public AssetId Clip;
    public f32 Time;
    public f32 Speed;
    public bool Loop;

    /// <summary>Clip being blended out during a cross-fade; empty when not blending.</summary>
    public AssetId BlendFromClip;

    public f32 BlendFromTime;

    /// <summary>0 = full <see cref="BlendFromClip"/>, 1 = full <see cref="Clip"/>.</summary>
    public f32 BlendWeight;

    /// <summary>Seconds for <see cref="BlendWeight"/> to advance from 0 to 1; 0 holds <see cref="BlendWeight"/> fixed.</summary>
    public f32 BlendDuration;
}
