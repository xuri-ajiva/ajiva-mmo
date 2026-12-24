namespace AimArena.Client;

/// <summary>Works out when somebody on foot puts a foot down: after each stride, and when landing.</summary>
public sealed class Footsteps
{
    /// <summary>Metres from one foot to the other.</summary>
    public const f32 WalkStride = 1.7f, SprintStride = 2.5f;

    /// <summary>Faster than this is a sprint, in m/s.</summary>
    private const f32 SprintSpeed = 6.5f;

    private const f32 StandingSpeed = 0.5f;

    /// <summary>A shorter time without ground, in seconds, is a step of a stair and no jump.</summary>
    private const f32 JumpSeconds = 0.25f;

    private f32 _way;
    private f32 _inAir;

    /// <summary>Which foot was put down last.</summary>
    public bool IsLeft { get; private set; }

    /// <param name="speed">Along the ground, in m/s.</param>
    /// <param name="sprints">How hard the foot came down; landing counts as sprinting.</param>
    /// <returns>Whether a foot was put down.</returns>
    public bool Move(f32 speed, bool isGrounded, f32 deltaTime, out bool sprints)
    {
        sprints = speed > SprintSpeed;
        if (!isGrounded)
        {
            _inAir += deltaTime;
            return false;
        }

        var landed = _inAir > JumpSeconds;
        _inAir = 0;
        var stride = sprints ? SprintStride : WalkStride;
        // Whoever starts to walk is halfway through a stride.
        _way = speed < StandingSpeed ? stride / 2 : _way + speed * deltaTime;
        if (!landed && _way < stride) return false;
        sprints |= landed;
        _way = landed ? 0 : _way - stride;
        IsLeft = !IsLeft;
        return true;
    }
}
