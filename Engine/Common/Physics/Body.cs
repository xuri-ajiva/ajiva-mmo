using System.Numerics;

namespace Engine.Common.Physics;

/// <summary>A body in a <see cref="PhysicsWorld"/>. The generation tells a destroyed body's id from its slot's next use.</summary>
public readonly record struct BodyId(i32 Index, u32 Generation)
{
    public static BodyId None => default;
    public bool IsNone => Generation == 0;
}

public enum BodyType : u8
{
    /// <summary>Never moves; others collide with it.</summary>
    Static,

    /// <summary>Moved by code through its velocity; pushes dynamic bodies and isn't pushed. Players, doors, mirrors.</summary>
    Kinematic,

    /// <summary>Moved by forces and contacts.</summary>
    Dynamic,
}

/// <summary>How a surface behaves in contact. Two materials combine: friction geometrically, restitution by the larger.</summary>
/// <param name="Friction">Coulomb friction coefficient; 0 is ice.</param>
/// <param name="Restitution">Bounciness: 0 stops dead, 1 bounces back as fast as it came.</param>
/// <param name="Density">kg/m³; only used when a body is created.</param>
/// <param name="Surface">What it is made of. Contacts go by the numbers; this is for what is seen and heard of them.</param>
public readonly record struct PhysicsMaterial(f32 Friction, f32 Restitution, f32 Density, SurfaceMaterial Surface = SurfaceMaterial.Default)
{
    public static PhysicsMaterial Default => new(0.6f, 0, 1000);
}

/// <summary>What a body is created with. <see cref="Position"/> is the shape's origin, not its centre of mass.</summary>
public record struct BodyDesc(Shape Shape)
{
    public BodyType Type = BodyType.Dynamic;
    public Vector3 Position;
    public Quaternion Rotation = Quaternion.Identity;
    public Vector3 LinearVelocity;
    public Vector3 AngularVelocity;
    public PhysicsMaterial Material = PhysicsMaterial.Default;
    public CollisionLayer Layer;
    public f32 LinearDamping;
    public f32 AngularDamping;
    public f32 GravityScale = 1;

    /// <summary>Starts asleep, so a level full of resting crates costs nothing until something touches them.</summary>
    public bool StartAsleep;

    /// <summary>Free for the owner, for example the ECS entity the body belongs to.</summary>
    public u64 UserData;
}

/// <summary>
/// A body's state. Positions are of the centre of mass (<see cref="Center"/>); <see cref="Origin"/> is where the
/// shape's frame is, which is what an entity's position means.
/// </summary>
public struct Body
{
    public Shape Shape { get; internal set; }
    public BodyType Type { get; internal set; }
    public PhysicsMaterial Material { get; internal set; }
    public CollisionLayer Layer { get; internal set; }
    public Vector3 Center { get; internal set; }
    public Quaternion Rotation { get; internal set; }
    public Vector3 LinearVelocity { get; internal set; }
    public Vector3 AngularVelocity { get; internal set; }
    public f32 Mass { get; internal set; }
    public u64 UserData { get; internal set; }
    public bool IsAwake { get; internal set; }

    /// <summary>Whether a contact pushed the body in the last step. One in free flight does what anyone can work out.</summary>
    public bool IsTouching { get; internal set; }

    public readonly Vector3 Origin => Center - Vector3.Transform(LocalCenter, Rotation);
    public readonly RigidTransform Transform => new(Origin, Rotation);

    internal Vector3 LocalCenter;
    internal f32 InverseMass;
    internal Matrix3 InverseInertiaLocal;
    internal Matrix3 InverseInertiaWorld;
    internal f32 LinearDamping;
    internal f32 AngularDamping;
    internal f32 GravityScale;

    /// <summary>What pulls the body in this step: gravity, and the wind of the volumes it is in.</summary>
    internal Vector3 Pull;

    /// <summary>Drag of the volumes it is in, on top of its own damping.</summary>
    internal f32 VolumeDrag;

    /// <summary>Distance of the farthest surface point from the centre of mass.</summary>
    internal f32 Extent;

    /// <summary>Where the body was when it last counted as moving; it rests while it stays close to this.</summary>
    internal Vector3 RestCenter;
    internal Quaternion RestRotation;

    /// <summary>The fastest contacts may leave the body in this step; see <see cref="PhysicsWorld"/>'s LimitSpeeds.</summary>
    internal f32 SpeedLimit;

    internal u32 Generation;
    internal bool InUse;
    public Aabb Bounds;
    internal f32 SleepTime;

    /// <summary>The group a sleeping body fell asleep with; waking one wakes all. -1 while awake or static.</summary>
    internal i32 SleepGroup;

    /// <summary>Index in the awake list, or -1.</summary>
    internal i32 AwakeIndex;

    /// <summary>Cells it occupies in the grid of resting bodies, while static or asleep.</summary>
    internal GridRange GridCells;

    // Pose at the start of the step; contacts measure how far bodies moved since.
    internal Vector3 StartCenter;
    internal Quaternion StartRotation;

    internal readonly bool IsDynamic => Type == BodyType.Dynamic;
}
