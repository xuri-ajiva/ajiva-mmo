using System.Numerics;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Core.Game;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;

namespace AimArena.Client;

/// <summary>Everyone's footsteps: the player's own from its movement, the others' from what servers send of them.</summary>
public sealed class ArenaSteps(ArenaSounds sounds, WalkingPlayer player, NClientEcsWorld world)
{
    /// <summary>From the middle of a player's body to its feet.</summary>
    private static readonly Vector3 ToFeet = new(0, -0.9f, 0);

    /// <summary>Servers don't say who stands on the ground; who goes up or down faster than this, in m/s, doesn't.</summary>
    private const f32 FallingSpeed = 0.5f;

    private readonly ComponentStore<RigidBody> _bodies = world.Store<RigidBody>();
    private readonly ComponentStore<Velocity> _velocities = world.Store<Velocity>();
    private readonly ComponentStore<Position> _positions = world.Store<Position>();
    private readonly Footsteps _own = new();
    private readonly Dictionary<EntityId, Footsteps> _others = [];
    private readonly HashSet<EntityId> _there = [];

    /// <summary>Call every frame, on the update thread.</summary>
    public void Update(f32 deltaTime)
    {
        if (player.State is { } state && _own.Move(AlongGround(state.Velocity), state.IsGrounded, deltaTime, out var sprints))
            sounds.Step(null, sprints, _own.IsLeft);

        using var sync = world.Sync.EnterScope();
        _there.Clear();
        foreach (var entity in world.Query(_bodies, _velocities, _positions))
        {
            if (_bodies.Get(entity).Layer != CollisionLayer.Player || world.IsOwnEntity(entity)) continue;
            _there.Add(entity);
            if (!_others.TryGetValue(entity, out var steps)) _others.Add(entity, steps = new Footsteps());
            var velocity = _velocities.Get(entity).Linear;
            if (steps.Move(AlongGround(velocity), MathF.Abs(velocity.Y) < FallingSpeed, deltaTime, out sprints))
                sounds.Step(_positions.Get(entity).Value + ToFeet, sprints, steps.IsLeft);
        }

        foreach (var entity in _others.Keys)
            if (!_there.Contains(entity)) _others.Remove(entity);
    }

    private static f32 AlongGround(Vector3 velocity) => new Vector2(velocity.X, velocity.Z).Length();
}
