using System.Numerics;

namespace Engine.Common.Physics;

/// <summary>How a <see cref="Character"/> is built and moves; metres and seconds.</summary>
public sealed record CharacterSettings
{
    public f32 Radius { get; init; } = 0.3f;
    public f32 Height { get; init; } = 1.8f;

    /// <summary>Above the feet; what a first-person camera sees from.</summary>
    public f32 EyeHeight { get; init; } = 1.65f;

    /// <summary>Steps up to this high are walked up and down; anything higher is a wall or a fall.</summary>
    public f32 StepHeight { get; init; } = 0.4f;

    /// <summary>Steeper ground, in degrees, can't be stood on: one slides down.</summary>
    public f32 MaxSlope { get; init; } = 50;

    /// <summary>Upwards speed of a jump, about 1.1 m high at normal gravity.</summary>
    public f32 JumpSpeed { get; init; } = 4.7f;

    /// <summary>How fast the wanted speed is reached on the ground and in the air, in m/s².</summary>
    public f32 GroundAcceleration { get; init; } = 60;
    public f32 AirAcceleration { get; init; } = 12;

    /// <summary>Per-contact impulse cap (N·s) when walking into dynamic bodies, so heavy blocks resist and nothing launches.</summary>
    public f32 MaxPushImpulse { get; init; } = 1200;
}

/// <summary>
/// Someone who walks through a <see cref="PhysicsWorld"/>: slopes, steps, jumps, and sliding along what is in the way.
/// Isn't a body, so it is stopped by bodies and doesn't push them.
/// </summary>
/// <remarks>
/// The capsule that collides starts <see cref="CharacterSettings.StepHeight"/> above the feet, and rays find the ground
/// below it. So a step needs no case of its own: the ground is just higher. Up is always +Y; a
/// <see cref="PhysicsVolume"/> with other gravity pulls the character, but doesn't turn it.
/// </remarks>
public sealed class Character
{
    /// <summary>Moves are cut into parts of this share of the radius, so nothing thin is stepped over.</summary>
    private const f32 PartOfRadius = 0.5f;

    private const i32 MaxParts = 64;

    /// <summary>Rounds of pushing out of what overlaps; a corner needs two.</summary>
    private const i32 Rounds = 3;

    /// <summary>Weaker downward gravity than this holds nobody on the ground.</summary>
    private const f32 HoldingGravity = 0.5f;

    /// <summary>Falling this far below the last ground counts as fallen out of the level.</summary>
    private const f32 Lost = 1000;

    private readonly CharacterSettings _settings;
    private readonly CapsuleShape _capsule;
    private readonly f32 _capsuleCenter;
    private readonly f32 _minGroundNormal;
    private readonly List<i32> _near = [];
    private readonly List<ShapeContact> _contacts = [];
    private Vector3 _groundNormal = Vector3.UnitY;
    private Vector3 _lastGround;

    /// <summary>How far the eye still lags behind a step that was taken at once.</summary>
    private f32 _eyeLag;

    public Character(Vector3 feet, CharacterSettings? settings = null)
    {
        _settings = settings ?? new CharacterSettings();
        var length = _settings.Height - _settings.StepHeight;
        _capsule = new CapsuleShape(MathF.Max(length / 2 - _settings.Radius, 0), _settings.Radius);
        _capsuleCenter = _settings.StepHeight + length / 2;
        _minGroundNormal = MathF.Cos(_settings.MaxSlope * MathF.PI / 180);
        Feet = _lastGround = feet;
    }

    public CharacterSettings Settings => _settings;
    public Vector3 Feet { get; private set; }
    public Vector3 Velocity { get; private set; }
    public bool IsGrounded { get; private set; }

    /// <summary>The eye; glides over steps.</summary>
    public Vector3 Eye => Feet + new Vector3(0, _settings.EyeHeight + _eyeLag, 0);

    /// <summary>The whole character as a capsule from feet to head, for showing it.</summary>
    public (CapsuleShape Shape, RigidTransform Transform) Outline =>
        (new CapsuleShape(_settings.Height / 2 - _settings.Radius, _settings.Radius),
            new RigidTransform(Feet + new Vector3(0, _settings.Height / 2, 0), Quaternion.Identity));

    /// <param name="wanted">Wanted velocity along the ground; its Y is ignored.</param>
    /// <param name="jump">Jumps if it stands.</param>
    public void Step(PhysicsWorld world, Vector3 wanted, bool jump, f32 deltaTime)
    {
        if (deltaTime <= 0) return;
        var before = Feet;
        var (gravity, wind, drag) = world.SurroundingsAt(Center, CollisionLayer.Player);
        var holds = gravity.Y < -HoldingGravity;
        IsGrounded &= holds;

        wanted.Y = 0;
        var speed = Velocity with { Y = 0 };
        var change = wanted - speed;
        var most = (IsGrounded ? _settings.GroundAcceleration : _settings.AirAcceleration) * deltaTime;
        // In the air one can steer, but letting go doesn't brake.
        if (!IsGrounded && wanted == Vector3.Zero) change = Vector3.Zero;
        if (change.LengthSquared() > most * most) change *= most / change.Length();
        speed += change;

        if (IsGrounded && jump)
        {
            Velocity = speed with { Y = _settings.JumpSpeed };
            IsGrounded = false;
        }
        else
        {
            Velocity = IsGrounded ? speed : speed with { Y = Velocity.Y };
        }

        if (!IsGrounded) Velocity = (Velocity + (gravity + wind * drag) * deltaTime) / (1 + drag * deltaTime);

        // Along the ground, so that a slope isn't left at the top of every step down.
        var way = Velocity;
        if (IsGrounded) way.Y = -(_groundNormal.X * way.X + _groundNormal.Z * way.Z) / _groundNormal.Y;
        way *= deltaTime;

        var reach = new Vector3(_settings.Radius + 0.1f, _settings.Height, _settings.Radius + 0.1f);
        _near.Clear();
        world.FindNear(new Aabb(Vector3.Min(Feet, Feet + way) - reach, Vector3.Max(Feet, Feet + way) + reach * 2), _near,
            world.Matrix.With(CollisionLayer.Player));

        var parts = Math.Clamp((i32)MathF.Ceiling(way.Length() / (_settings.Radius * PartOfRadius)), 1, MaxParts);
        for (var part = 0; part < parts; part++)
        {
            Feet += way / parts;
            way = PushOut(world, way);
            if (holds && Velocity.Y <= 0) FindGround(world);
            else IsGrounded = false;
            if (IsGrounded) way.Y = -(_groundNormal.X * way.X + _groundNormal.Z * way.Z) / _groundNormal.Y;
        }

        _eyeLag *= MathF.Exp(-15 * deltaTime);
        if (IsGrounded) _lastGround = Feet;
        else if (world.IsDiscarded(before + Vector3.UnitY, Feet + Vector3.UnitY, CollisionLayer.Player) || Feet.Y < _lastGround.Y - Lost) Return();
    }

    private Vector3 Center => Feet + new Vector3(0, _capsuleCenter, 0);

    /// <summary>Back to where it last stood: it fell out of the level.</summary>
    private void Return()
    {
        Feet = _lastGround;
        Velocity = Vector3.Zero;
        _eyeLag = 0;
    }

    /// <summary>Moves out of what the capsule overlaps, and takes away the speed towards it.</summary>
    /// <returns>What is left of <paramref name="way"/>.</returns>
    private Vector3 PushOut(PhysicsWorld world, Vector3 way)
    {
        for (var round = 0; round < Rounds; round++)
        {
            _contacts.Clear();
            world.CollideWith(_capsule, new RigidTransform(Center, Quaternion.Identity), _near, _contacts);
            var push = Vector3.Zero;
            foreach (var contact in _contacts)
            {
                var depth = -contact.Manifold.MinSeparation;
                if (depth <= 0) continue;
                var outwards = -contact.Manifold.Normal; // the normal points from the capsule to the body
                if (IsGrounded && outwards.Y > 0 && outwards.Y < _minGroundNormal)
                {
                    // Too steep to walk: a wall for someone on the ground, or running at it would climb it.
                    var flat = new Vector3(outwards.X, 0, outwards.Z).Length();
                    if (flat < 1e-3f) continue;
                    outwards = new Vector3(outwards.X, 0, outwards.Z) / flat;
                    depth /= flat;
                }

                var missing = depth - Vector3.Dot(push, outwards);
                if (missing > 0) push += outwards * missing;
                if (round == 0 && contact.Manifold.Count > 0)
                {
                    var towards = -outwards;
                    var approach = Vector3.Dot(Velocity, towards);
                    if (approach > 0.05f)
                        world.PushBody(contact.BodyIndex, towards, approach, contact.Manifold.Points[0].PointB,
                            _settings.MaxPushImpulse);
                }
                way = WithoutTowards(way, outwards);
                Velocity = WithoutTowards(Velocity, outwards);
            }

            if (push == Vector3.Zero) break;
            Feet += push;
        }

        return way;

        static Vector3 WithoutTowards(Vector3 v, Vector3 outwards) => v - outwards * MathF.Min(Vector3.Dot(v, outwards), 0);
    }

    /// <summary>
    /// Stands on the highest ground under the capsule: up to a step above the feet, and while walking also a step below,
    /// so that stairs and slopes are walked down.
    /// </summary>
    private void FindGround(PhysicsWorld world)
    {
        var from = _settings.StepHeight + _settings.Radius; // the middle of the capsule's lower end: never inside the ground
        var below = IsGrounded ? _settings.StepHeight : 0.02f;
        var ring = _settings.Radius * 0.7f;
        var found = false;
        var height = f32.MinValue;
        foreach (var (x, z) in ((f32, f32)[])[(0, 0), (ring, 0), (-ring, 0), (0, ring), (0, -ring)])
        {
            if (world.RayCastAmong(_near, Feet + new Vector3(x, from, z), -Vector3.UnitY, from + below) is not { } hit) continue;
            if (hit.Normal.Y < _minGroundNormal || hit.Point.Y <= height || hit.Point.Y > Feet.Y + _settings.StepHeight + 0.01f) continue;
            (found, height, _groundNormal) = (true, hit.Point.Y, hit.Normal);
        }

        if (!found)
        {
            IsGrounded = false;
            return;
        }

        // The highest point of a slope under the ring is above its middle; stand where the slope is under the feet.
        if (_groundNormal.Y < 0.999f &&
            world.RayCastAmong(_near, Feet + new Vector3(0, from, 0), -Vector3.UnitY, from + below) is { } middle &&
            Vector3.Dot(middle.Normal, _groundNormal) > 0.999f)
            height = middle.Point.Y;

        if (IsGrounded) _eyeLag -= height - Feet.Y;
        Feet = Feet with { Y = height };
        Velocity = Velocity with { Y = 0 };
        IsGrounded = true;
    }
}
