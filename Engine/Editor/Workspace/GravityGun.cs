using System.Numerics;
using Engine.Common.Core.Ecs;
using Hexa.NET.ImGui;

namespace Engine.Editor.Workspace;

/// <summary>A world whose bodies a <see cref="GravityGun"/> can move. Takes the world's lock itself.</summary>
public interface IGravityGunTarget
{
    /// <summary>The movable body a ray meets first, and where; null when something fixed is in front of it.</summary>
    (EntityId Entity, Vector3 Point)? Find(Vector3 origin, Vector3 direction, f32 reach);

    /// <summary>Null once it is gone.</summary>
    Vector3? PositionOf(EntityId entity);

    /// <summary>Lasts a moment, so it is called every frame.</summary>
    void Hold(EntityId entity, Vector3 at);

    void Release(EntityId entity);
    void Throw(EntityId entity, Vector3 velocity);
}

/// <summary>
/// Picks bodies up with the mouse in the viewport: held while the left button is down, in front of the camera where the
/// mouse points. The wheel brings it closer or farther, and <see cref="ThrowKey"/> throws it, or whatever is pointed at.
/// </summary>
public sealed class GravityGun
{
    public const ImGuiKey ThrowKey = ImGuiKey.T;
    public const string Help = "Hold the left mouse button on a body to carry it, wheel: distance, T: throw";

    private const f32 Reach = 60, LeastDistance = 1.5f, ThrowSpeed = 18, DistancePerNotch = 1.15f;

    private (IGravityGunTarget Target, EntityId Entity, Vector3 Offset, f32 Distance)? _held;

    /// <summary>Whether the user wants it in the live world; a level that plays always has it.</summary>
    public bool Enabled { get; set; }

    public EntityId? Held => _held?.Entity;

    /// <summary>Call every frame while the target's viewport is shown.</summary>
    /// <returns>Whether it used this frame's click.</returns>
    public bool Update(IGravityGunTarget? target, ViewportProjection screen, bool isHovered)
    {
        if (_held is { } old && !ReferenceEquals(old.Target, target)) Drop();
        if (target is null) return false;

        var eye = screen.View.Position;
        var direction = screen.RayThrough(ImGui.GetMousePos());
        var throws = !ImGui.GetIO().WantTextInput && ImGui.IsKeyPressed(ThrowKey, false);
        if (_held is { } held)
        {
            if (target.PositionOf(held.Entity) is null || !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                Drop();
                return false;
            }

            if (throws)
            {
                target.Throw(held.Entity, direction * ThrowSpeed);
                _held = null;
                return true;
            }

            var distance = held.Distance * MathF.Pow(DistancePerNotch, ImGui.GetIO().MouseWheel);
            held.Distance = Math.Clamp(distance, LeastDistance, Reach);
            _held = held;
            target.Hold(held.Entity, eye + direction * held.Distance + held.Offset);
            return true;
        }

        var grabs = ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        if (!isHovered || !(grabs || throws) || target.Find(eye, direction, Reach) is not var (entity, point)) return false;
        if (throws) target.Throw(entity, direction * ThrowSpeed);
        else if (target.PositionOf(entity) is { } position)
            _held = (target, entity, position - point, Math.Max(LeastDistance, Vector3.Distance(eye, point)));
        return true;
    }

    private void Drop()
    {
        if (_held is not { } held) return;
        _held = null;
        held.Target.Release(held.Entity);
    }
}
