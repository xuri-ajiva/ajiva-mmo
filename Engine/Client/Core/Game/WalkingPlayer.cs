using System.Numerics;
using Engine.Common.Physics;

namespace Engine.Client.Core.Game;

/// <summary>
/// The player on foot: takes what the keyboard wants from <see cref="PlayerCamera"/>, and walks in the client's own
/// physics, stepped by <see cref="ClientPhysicsSystem"/>. Servers only hear where it is, like for a flying camera; it
/// is no entity there, so it pushes nothing and others don't see it.
/// </summary>
public sealed class WalkingPlayer
{
    private readonly Lock _lock = new();
    private Character? _character;
    private Vector3 _wanted;
    private bool _jump;

    /// <summary>Whether there is a player on foot.</summary>
    public bool Exists
    {
        get
        {
            using var scope = _lock.EnterScope();
            return _character is not null;
        }
    }

    /// <summary>The eye, or null while nobody is on foot.</summary>
    public Vector3? Eye
    {
        get
        {
            using var scope = _lock.EnterScope();
            return _character?.Eye;
        }
    }

    public (Vector3 Velocity, bool IsGrounded, (CapsuleShape Shape, RigidTransform Transform) Outline)? State
    {
        get
        {
            using var scope = _lock.EnterScope();
            return _character is { } c ? (c.Velocity, c.IsGrounded, c.Outline) : null;
        }
    }

    /// <summary>Puts the player on its feet with its eye at <paramref name="eye"/>; it falls to the ground from there.</summary>
    public void Start(Vector3 eye)
    {
        var settings = new CharacterSettings();
        using var scope = _lock.EnterScope();
        _character = new Character(eye - new Vector3(0, settings.EyeHeight, 0), settings);
        _wanted = Vector3.Zero;
        _jump = false;
    }

    public void Stop()
    {
        using var scope = _lock.EnterScope();
        _character = null;
    }

    /// <param name="wanted">Velocity along the ground, until told otherwise.</param>
    /// <param name="jump">Jumps in the next step, if it stands then.</param>
    public void Want(Vector3 wanted, bool jump)
    {
        using var scope = _lock.EnterScope();
        _wanted = wanted;
        _jump |= jump;
    }

    /// <summary>Call with the lock held that guards <paramref name="physics"/>.</summary>
    public void Step(PhysicsWorld physics, f32 deltaTime)
    {
        using var scope = _lock.EnterScope();
        _character?.Step(physics, _wanted, _jump, deltaTime);
        _jump = false;
    }
}
