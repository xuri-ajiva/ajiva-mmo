using Engine.Client.Renderer.ClientCommon;
using System.Numerics;
using Engine.Client.Renderer;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;

namespace Engine.Client.Core.Game;

/// <summary>
/// Shows what physics works with as lines: colliders by what they are doing, volumes by what they do, and the player on
/// foot. What is behind the scene shows faintly.
/// </summary>
/// <remarks>
/// Bodies are drawn where physics has them, at the last tick; what is drawn of an entity glides between ticks, so a fast
/// one is a little ahead of its picture.
/// </remarks>
public sealed class PhysicsDebugView(NClientEcsWorld world, ClientPhysicsSystem physics, PlayerCamera playerCamera, Scene scene)
    : IDebugLineSource
{
    public static readonly Vector4 Level = new(0.55f, 0.6f, 0.65f, 0.5f), Resting = new(0.3f, 0.55f, 1, 0.9f),
        Moving = new(1, 0.85f, 0.2f, 1), Kinematic = new(1, 0.5f, 0.1f, 1), Player = new(0.3f, 1, 0.4f, 1);

    public static readonly Vector4 Deletes = new(1, 0.25f, 0.2f, 0.9f), Gravity = new(0.8f, 0.4f, 1, 0.9f),
        Wind = new(0.3f, 0.95f, 1, 0.9f), Trigger = new(1, 1, 1, 0.8f), Mood = new(1, 0.7f, 0.35f, 0.7f);

    private readonly List<BodyId> _bodies = [];

    public bool Colliders { get; set; }
    public bool Volumes { get; set; }

    /// <summary>Colliders farther from the camera than this aren't shown.</summary>
    public f32 Radius { get; set; } = 40;

    /// <summary>Lines in the last frame, and how many were too many.</summary>
    public (i32 Shown, i32 LeftOut) Lines { get; private set; }

    public void AddLines(DebugLines lines, in CameraViews camera)
    {
        var from = camera.View.Position;
        // Somebody who looks on sees the player; from inside its head there is nothing to see.
        if ((Colliders || !playerCamera.IsFirstPerson) && playerCamera.Player.State is { } walking)
            lines.Add(walking.Outline.Shape, walking.Outline.Transform, default, Player);
        if (Colliders)
        {
            using var sync = world.Sync.EnterScope();
            AddColliders(lines, physics.Physics, from, Radius, _bodies);
        }

        if (Volumes) AddVolumes(lines, physics.Level, scene.CurrentLevelData?.Zones, from);
        Lines = (lines.Count, lines.LeftOut);
    }

    public static void AddColliders(DebugLines lines, PhysicsWorld physics, Vector3 from, f32 radius, List<BodyId> bodies)
    {
        var near = Aabb.Around(from, new Vector3(radius));
        bodies.Clear();
        physics.Find(near, bodies);
        foreach (var id in bodies)
        {
            ref readonly var body = ref physics.Get(id);
            var color = body switch
            {
                { Type: BodyType.Kinematic } => Kinematic,
                { IsAwake: true } => Moving,
                { UserData: 0, Type: BodyType.Static } => Level,
                _ => Resting,
            };
            lines.Add(body.Shape, body.Transform, near, color);
        }
    }

    public static Vector4 ColorOf(LevelTriggerVolume trigger) => trigger.Effects switch
    {
        null => Trigger,
        { Delete: true } => Deletes,
        { Gravity: not null } => Gravity,
        _ => Wind,
    };

    public static void AddVolumes(DebugLines lines, LevelColliderSet? level, IReadOnlyList<LevelZone>? zones, Vector3 from)
    {
        const f32 reach = 100; // of a volume without end, such as below a level, only the part near the camera
        foreach (var trigger in level?.Triggers ?? [])
        {
            lines.AddVolume(new RigidTransform(trigger.Position, Quaternion.Normalize(trigger.Rotation)),
                Vector3.Abs(trigger.Size) / 2, from, reach, ColorOf(trigger));
        }

        foreach (var zone in zones ?? [])
            lines.AddVolume(new RigidTransform(zone.Position, Quaternion.Normalize(zone.Rotation)), Vector3.Abs(zone.Size) / 2, from,
                reach, Mood);
    }
}
