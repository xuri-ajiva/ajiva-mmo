using System.Numerics;
using Common.Assets;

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

[EcsComponent(Storage = ComponentStorage.Dense, Sync = ComponentSync.Workers)]
public partial struct Velocity
{
    public Vector3 Linear;
    public Vector3 Angular;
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
