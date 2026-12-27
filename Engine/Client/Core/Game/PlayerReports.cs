using System.Numerics;

namespace Engine.Client.Core.Game;

/// <summary>
/// Decides when servers hear of the player again: once it differs from what they heard last, however slowly it got there,
/// but no more often than they can use.
/// </summary>
public sealed class PlayerReports
{
    /// <summary>Half a server tick, so that every tick has a fresh one.</summary>
    public const f32 MinSeconds = 0.01f;

    private const f32 MinDistance = 0.01f, MinSpeedChange = 0.05f, MaxSameRotation = 0.9999f;

    private (Vector3 Position, Quaternion Rotation, Vector3 Velocity)? _last;
    private f32 _since;

    /// <summary>The next one is due in any case, such as after a server was added.</summary>
    public void Reset() => _last = null;

    /// <summary>Whether to send this now; if so it counts as sent.</summary>
    public bool IsDue(Vector3 position, Quaternion rotation, Vector3 velocity, f32 deltaTime)
    {
        _since += deltaTime;
        if (_last is { } last)
        {
            if (_since < MinSeconds) return false;
            if (Vector3.Distance(last.Position, position) < MinDistance && Vector3.Distance(last.Velocity, velocity) < MinSpeedChange &&
                MathF.Abs(Quaternion.Dot(last.Rotation, rotation)) > MaxSameRotation) return false;
        }

        _last = (position, rotation, velocity);
        _since = 0;
        return true;
    }
}
