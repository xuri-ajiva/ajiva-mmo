using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Common;
using Common.Ecs;
using Common.Systems;
using Interception;
using Server.Common.Core;
using Floats = System.Numerics.Vector<float>;
using Mask = System.Numerics.Vector<int>;

namespace Server.Systems;

/// <summary>Gravity, a bounce at the ground and rotation, for everything with a <see cref="Velocity"/>.</summary>
/// <remarks>Computes on as many entities at once as the CPU has lanes, and on all cores; see <see cref="Lanes"/>.</remarks>
[ExcludeFromInterception]
public sealed class SimplePhysicsSystem : IServerSystem
{
    private const f32 Gravity = 9.81f;
    private const f32 GroundY = 1;
    private const f32 MaxFallSpeed = 20;

    // Offsets in floats within the components.
    private const i32 LinearOffset = 0;
    private const i32 AngularOffset = 3;
    private static readonly i32 VelocityStride = Unsafe.SizeOf<Velocity>() / sizeof(f32);

    private readonly NServerEcs _world;
    private readonly PageJob _stepPage;
    private readonly Action _step;
    private f32 _deltaTime;

    public SimplePhysicsSystem(NServerEcs world)
    {
        _world = world;
        _stepPage = StepPage;
        _step = () => _world.Query(_world.Velocity, _world.Position, _world.Rotation).ForEachPage(_stepPage);
    }

    public void Tick(UpdateInfo info) => Step(info.DeltaTime);

    public void Step(f32 deltaTime)
    {
        using var act = Instrumentation.NamedTrace("PhysicsSystem.Step");
        _deltaTime = deltaTime;
        _world.DoLocked(_step);
    }

    private void StepPage(in EntityPage page)
    {
        var velocities = page.Edit(_world.Velocity);
        var velocityFields = MemoryMarshal.Cast<Velocity, f32>(velocities);
        var positionFields = MemoryMarshal.Cast<Position, f32>(page.Edit(_world.Position));
        var rotationFields = MemoryMarshal.Cast<Rotation, f32>(page.Edit(_world.Rotation));

        for (var word = 0; word < EntityPage.Words; word++)
        {
            var entities = page.Present[word];
            if (entities == 0) continue;
            var turned = 0UL;
            for (var lane = 0; lane < 64; lane += Floats.Count)
            {
                var present = Lanes.Mask(entities, lane);
                var first = word * 64 + lane;
                var velocity = velocityFields[(first * VelocityStride)..];
                Fall(present, velocities[first..], velocity[LinearOffset..], positionFields[(first * 4)..]);
                // One float early, because angular is the last of the fields and four are read.
                Lanes.Load(velocity[(AngularOffset - 1)..], VelocityStride, out _, out var x, out var y, out var z);
                var turning = Vector.AndNot(present, Vector.Equals(x, Floats.Zero) & Vector.Equals(y, Floats.Zero) &
                                                     Vector.Equals(z, Floats.Zero));
                if (turning == Mask.Zero) continue;
                Turn(turning, x, y, z, rotationFields[(first * 4)..]);
                turned |= Lanes.Bits(turning, lane);
            }

            page.MarkChanged(_world.Velocity, word, entities);
            page.MarkChanged(_world.Position, word, entities);
            page.MarkChanged(_world.Rotation, word, turned); // a rotation that doesn't change isn't sent
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Fall(Mask present, Span<Velocity> velocities, ReadOnlySpan<f32> linear, Span<f32> positions)
    {
        var deltaTime = new Floats(_deltaTime);
        Lanes.Load(linear, VelocityStride, out var vx, out var vy, out var vz, out _);
        Lanes.Load(positions, 4, out var x, out var y, out var z, out var level);

        var below = Vector.LessThan(y, new Floats(GroundY));
        var speed = Vector.ConditionalSelect(below, -vy, vy - Gravity * deltaTime);
        speed = Vector.Min(Vector.Max(speed, new Floats(-MaxFallSpeed)), new Floats(MaxFallSpeed));
        var height = Vector.Max(y, new Floats(GroundY)) + speed * deltaTime;

        Lanes.Store(positions, Vector.ConditionalSelect(present, x + vx * deltaTime, x),
            Vector.ConditionalSelect(present, height, y), Vector.ConditionalSelect(present, z + vz * deltaTime, z),
            level);
        speed = Vector.ConditionalSelect(present, speed, vy);
        for (var lane = 0; lane < Floats.Count; lane++) velocities[lane].Linear.Y = speed[lane];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Turn(Mask turning, Floats angularX, Floats angularY, Floats angularZ, Span<f32> rotations)
    {
        Lanes.Load(rotations, 4, out var x, out var y, out var z, out var w);
        var half = new Floats(_deltaTime * 0.5f);
        var (sinX, cosX) = Vector.SinCos(angularX * half);
        var (sinY, cosY) = Vector.SinCos(angularY * half);
        var (sinZ, cosZ) = Vector.SinCos(angularZ * half);

        // Quaternion.CreateFromYawPitchRoll
        var deltaX = cosY * sinX * cosZ + sinY * cosX * sinZ;
        var deltaY = sinY * cosX * cosZ - cosY * sinX * sinZ;
        var deltaZ = cosY * cosX * sinZ - sinY * sinX * cosZ;
        var deltaW = cosY * cosX * cosZ + sinY * sinX * sinZ;

        // Quaternion.Concatenate(rotation, delta)
        var turnedX = deltaX * w + x * deltaW + (deltaY * z - deltaZ * y);
        var turnedY = deltaY * w + y * deltaW + (deltaZ * x - deltaX * z);
        var turnedZ = deltaZ * w + z * deltaW + (deltaX * y - deltaY * x);
        var turnedW = deltaW * w - (deltaX * x + deltaY * y + deltaZ * z);

        var scale = Floats.One / Vector.SquareRoot(turnedX * turnedX + turnedY * turnedY + turnedZ * turnedZ +
                                                   turnedW * turnedW);
        Lanes.Store(rotations, Vector.ConditionalSelect(turning, turnedX * scale, x),
            Vector.ConditionalSelect(turning, turnedY * scale, y), Vector.ConditionalSelect(turning, turnedZ * scale, z),
            Vector.ConditionalSelect(turning, turnedW * scale, w));
    }
}
