using Engine.Client.Renderer.ClientCommon;
using System.Diagnostics;
using System.Numerics;
using Engine.Editor.Management;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;

namespace Engine.Editor.Workspace;

/// <summary>
/// Moves and deletes entities of the live world, on the server that has them and only with a management connection to it.
/// Render thread only.
/// </summary>
public sealed class LiveEntityTools(NClientEcsWorld world, ManagementClient management)
{
    /// <summary>Moves are sent this often, about as often as servers tick.</summary>
    private static readonly TimeSpan SendInterval = TimeSpan.FromMilliseconds(40);

    private i64 _lastSend;
    private Action? _unsent;

    /// <summary>Whether the entity can be moved and deleted: its server listens, and it isn't what this client plays.</summary>
    public bool CanEdit(EntityId entity) => NameOf(entity) is { } name && !world.IsOwnEntity(entity) && management.CanEdit(name.Server);

    /// <summary>Puts the entity somewhere, by what the gizmo changes. Call <see cref="EndMove"/> after the last one.</summary>
    public void Move(EntityId entity, GizmoMode mode, Vector3 position, Quaternion rotation, Vector3 scale)
    {
        _unsent = () => Send(entity, mode, position, rotation, scale);
        if (Stopwatch.GetElapsedTime(_lastSend) < SendInterval) return;
        _lastSend = Stopwatch.GetTimestamp();
        EndMove();
    }

    /// <summary>Sends the last move if it came too soon after the one before.</summary>
    public void EndMove()
    {
        _unsent?.Invoke();
        _unsent = null;
    }

    public void Delete(EntityId entity)
    {
        if (NameOf(entity) is { } name) management.DeleteEntity(name);
    }

    private void Send(EntityId entity, GizmoMode mode, Vector3 position, Quaternion rotation, Vector3 scale)
    {
        if (NameOf(entity) is not { } name) return;
        switch (mode)
        {
            case GizmoMode.Rotate:
                Set(new Rotation(rotation));
                break;
            case GizmoMode.Scale:
                Set(new Scale { Value = scale });
                break;
            default:
                Position before;
                using (world.Sync.EnterScope())
                    if (!world.Position.TryGet(entity, out before)) return;
                Set(before with { Value = position });
                break;
        }

        // A body would go on falling, faster and faster, while it is held.
        if (IsLooseBody(entity)) Set(new Velocity());

        void Set<T>(T component) where T : struct, IEcsComponent<T> =>
            management.SetComponent(name, ComponentTypes.Get<T>(), component);
    }

    private bool IsLooseBody(EntityId entity)
    {
        using var sync = world.Sync.EnterScope();
        return world.Store<Velocity>().Has(entity) && world.Store<RigidBody>().TryGet(entity, out var body) && body.Type == BodyType.Dynamic;
    }

    /// <summary>What its server calls it now; that changes when it crosses into another server's region.</summary>
    private NetEntId? NameOf(EntityId entity)
    {
        using var sync = world.Sync.EnterScope();
        return world.NetState.TryGet(entity, out var state) ? state.Id : null;
    }
}
