using Engine.Client.Renderer.ClientCommon;
using System.Diagnostics;
using System.Numerics;
using Engine.Client.Core.Game;
using Engine.Client.Core.Networking;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;

namespace Engine.Editor.Workspace;

/// <summary>The live world's bodies. The servers move them; this client finds them in its own copy.</summary>
internal sealed class LiveGravityGunTarget(ClientNetworkManager network, ClientPhysicsSystem physics, NClientEcsWorld world)
    : IGravityGunTarget
{
    /// <summary>Holds are sent this often, about as often as servers tick.</summary>
    private static readonly TimeSpan HoldInterval = TimeSpan.FromMilliseconds(40);

    private i64 _lastHold;

    public (EntityId Entity, Vector3 Point)? Find(Vector3 origin, Vector3 direction, f32 reach)
    {
        using var sync = world.Sync.EnterScope();
        return physics.Physics.RayCast(origin, direction, reach) is { } hit && physics.TryGetEntity(hit.Body, out var entity) &&
               world.Store<RigidBody>().TryGet(entity, out var body) && body.Type == BodyType.Dynamic
            ? (entity, hit.Point)
            : null;
    }

    public Vector3? PositionOf(EntityId entity)
    {
        using var sync = world.Sync.EnterScope();
        return world.Position.TryGet(entity, out var position) ? position.Value : null;
    }

    public void Hold(EntityId entity, Vector3 at)
    {
        if (Stopwatch.GetElapsedTime(_lastHold) < HoldInterval || NameOf(entity) is not { } name) return;
        _lastHold = Stopwatch.GetTimestamp();
        network.HoldBody(name, at);
    }

    public void Release(EntityId entity)
    {
        if (NameOf(entity) is { } name) network.ReleaseBody(name);
    }

    public void Throw(EntityId entity, Vector3 velocity)
    {
        if (NameOf(entity) is { } name) network.ThrowBody(name, velocity);
    }

    /// <summary>What its server calls it now; that changes when it crosses into another server's region.</summary>
    private NetEntId? NameOf(EntityId entity)
    {
        using var sync = world.Sync.EnterScope();
        return world.NetState.TryGet(entity, out var state) ? state.Id : null;
    }
}
