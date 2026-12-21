using System.Collections.Concurrent;
using System.Numerics;
using Common.Physics;

namespace Client.Game;

/// <summary>Pieces to draw: in their group's frame, placed by <see cref="Transform"/>.</summary>
/// <param name="Pieces">A new array whenever the group's pieces change, so it can key a mesh.</param>
public sealed record DestructionDraw(ConvexHull[] Pieces, RigidTransform Transform, bool Loose);

/// <summary>
/// Destruction tried out on this client only (P13.1 before P9): houses of blocks built where the camera looks, bored
/// and sliced from the camera, in the client's own physics world. Nothing is sent to the servers; their bodies collide
/// with the houses here, and get corrected back.
/// </summary>
/// <remarks>
/// Commands come from any thread and run on the physics thread at its next update, as do the draws it publishes.
/// </remarks>
public sealed class DestructionDemo
{
    private const f32 Reach = 200;

    private static readonly PhysicsMaterial Plaster = new(Friction: 0.4f, Restitution: 0, Density: 1800);

    private readonly ConcurrentQueue<Action<PhysicsWorld>> _commands = new();
    private readonly List<StructureBody> _houses = [];
    private DestructionDraw[] _draws = [];

    /// <summary>What to draw, as of the last physics update.</summary>
    public DestructionDraw[] Draws => Volatile.Read(ref _draws);

    /// <summary>The last command's outcome, for showing.</summary>
    public string Status { get; private set; } = "";

    /// <summary>A house standing where the ray from the eye meets the world, facing back along it.</summary>
    public void Build(Vector3 eye, Vector3 direction, i32 width, i32 depth, i32 rows) => _commands.Enqueue(world =>
    {
        if (world.RayCast(eye, direction, Reach, IsOurs) is not { } hit)
        {
            Status = "Nothing to build on there.";
            return;
        }

        var facing = new Vector3(-direction.X, 0, -direction.Z);
        var yaw = facing.LengthSquared() < 1e-6f ? 0 : MathF.Atan2(facing.X, facing.Z);
        var transform = new RigidTransform(hit.Point, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
        var structure = new Structure(StructureBuilders.BlockHouse(width, depth, rows));
        _houses.Add(new StructureBody(world, structure, transform, Plaster));
        Status = $"Built a house of {structure.Count} pieces at {hit.Point:F1}.";
    });

    /// <summary>A beam of <paramref name="radius"/> from the eye along the view, through every house in its way.</summary>
    public void Bore(Vector3 eye, Vector3 direction, f32 radius) => _commands.Enqueue(_ =>
    {
        direction = Vector3.Normalize(direction);
        var beam = HullCutter.Cylinder(radius, Reach / 2, sides: 16);
        var along = new RigidTransform(eye + direction * (Reach / 2), FromYTo(direction));
        Report("Bored", house => house.Cut(beam, along));
    });

    /// <summary>A plane through the eye that holds the view direction, turned <paramref name="tilt"/> radians from level.</summary>
    public void Slice(Vector3 eye, Vector3 direction, Vector3 right, f32 tilt) => _commands.Enqueue(_ =>
    {
        direction = Vector3.Normalize(direction);
        var level = Vector3.Normalize(Vector3.Cross(right, direction)); // the view's up
        var normal = Vector3.Normalize(level * MathF.Cos(tilt) + Vector3.Normalize(right) * MathF.Sin(tilt));
        Report("Sliced", house => house.Slice(CutPlane.Through(eye, normal)));
    });

    /// <summary>Takes every house and its loose parts away.</summary>
    public void Clear() => _commands.Enqueue(_ =>
    {
        foreach (var house in _houses) house.Remove();
        _houses.Clear();
        Status = "Cleared.";
    });

    /// <summary>Runs what was asked since the last update; on the physics thread, before it steps.</summary>
    internal void ApplyCommands(PhysicsWorld world)
    {
        while (_commands.TryDequeue(out var command)) command(world);
    }

    /// <summary>Publishes where everything is; on the physics thread, after it stepped.</summary>
    internal void Publish(PhysicsWorld world)
    {
        if (_houses.Count == 0)
        {
            if (_draws.Length > 0) Volatile.Write(ref _draws, []);
            return;
        }

        var draws = new List<DestructionDraw>();
        foreach (var house in _houses)
        {
            if (house.StandingPieces.Length > 0) draws.Add(new DestructionDraw(house.StandingPieces, house.Transform, false));
            foreach (var loose in house.Loose)
                if (world.IsValid(loose.Body))
                    draws.Add(new DestructionDraw(loose.Pieces, world.Get(loose.Body).Transform, true));
        }

        Volatile.Write(ref _draws, [.. draws]);
    }

    private void Report(string verb, Func<StructureBody, StructureCut> cut)
    {
        i32 cutPieces = 0, loose = 0, debris = 0;
        foreach (var house in _houses)
        {
            var result = cut(house);
            cutPieces += result.Removed.Count;
            loose += result.Loose.Count;
            debris += result.Debris.Count;
        }

        Status = cutPieces == 0 ? $"{verb}: missed." : $"{verb}: {cutPieces} pieces cut, {loose} parts came loose, {debris} bits of debris.";
    }

    private bool IsOurs(BodyId body)
    {
        foreach (var house in _houses)
        {
            if (house.Standing == body) return true;
            foreach (var loose in house.Loose)
                if (loose.Body == body) return true;
        }

        return false;
    }

    /// <summary>The rotation that turns +Y onto <paramref name="direction"/> (unit length).</summary>
    private static Quaternion FromYTo(Vector3 direction)
    {
        var dot = Vector3.Dot(Vector3.UnitY, direction);
        if (dot > 0.9999f) return Quaternion.Identity;
        if (dot < -0.9999f) return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        var axis = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, direction));
        return Quaternion.CreateFromAxisAngle(axis, MathF.Acos(dot));
    }
}
