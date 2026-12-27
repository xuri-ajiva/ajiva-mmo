using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Engine.Common.Core;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Systems;
using Engine.Interception;
using Engine.Server.Core;
using Floats = System.Numerics.Vector<float>;
using Mask = System.Numerics.Vector<int>;

namespace Engine.Server.GameServer.Systems;

/// <summary>
/// Moves and turns entities by their <see cref="Velocity"/> alone: no gravity, no collisions. For things that just
/// drift or spin, such as decorations; entities with a <see cref="RigidBody"/> belong to <see cref="PhysicsSystem"/>.
/// </summary>
/// <remarks>Computes on as many entities at once as the CPU has lanes, and on all cores; see <see cref="Lanes"/>.</remarks>
[ExcludeFromInterception]
public sealed class FreeMotionSystem : IServerSystem
{
    // Offsets in floats within the components.
    private const i32 LinearOffset = 0;
    private const i32 AngularOffset = 3;
    private static readonly i32 VelocityStride = Unsafe.SizeOf<Velocity>() / sizeof(f32);

    private readonly NServerEcs _world;
    private readonly PageJob _stepPage;
    private readonly Action _step;
    private f32 _deltaTime;

    public FreeMotionSystem(NServerEcs world)
    {
        _world = world;
        _stepPage = StepPage;
        _step = () => _world.Query(_world.Velocity, _world.Position, _world.Rotation).Without(_world.RigidBody)
            .ForEachPage(_stepPage);
    }

    public void Tick(UpdateInfo info) => Step(info.DeltaTime);

    public void Step(f32 deltaTime)
    {
        using var act = Instrumentation.NamedTrace("FreeMotionSystem.Step");
        _deltaTime = deltaTime;
        _world.DoLocked(_step);
    }

    private void StepPage(in EntityPage page)
    {
        var velocityFields = MemoryMarshal.Cast<Velocity, f32>(page.Read(_world.Velocity));
        var positionFields = MemoryMarshal.Cast<Position, f32>(page.Edit(_world.Position));
        var rotationFields = MemoryMarshal.Cast<Rotation, f32>(page.Edit(_world.Rotation));

        for (var word = 0; word < EntityPage.Words; word++)
        {
            var entities = page.Present[word];
            if (entities == 0) continue;
            var moved = 0UL;
            var turned = 0UL;
            for (var lane = 0; lane < 64; lane += Floats.Count)
            {
                var present = Lanes.Mask(entities, lane);
                var first = word * 64 + lane;
                var velocity = velocityFields[(first * VelocityStride)..];

                Lanes.Load(velocity[LinearOffset..], VelocityStride, out var vx, out var vy, out var vz, out _);
                var moving = Vector.AndNot(present, IsZero(vx, vy, vz));
                if (moving != Mask.Zero)
                {
                    Move(moving, vx, vy, vz, positionFields[(first * 4)..]);
                    moved |= Lanes.Bits(moving, lane);
                }

                // One float early, because angular is the last of the fields and four are read.
                Lanes.Load(velocity[(AngularOffset - 1)..], VelocityStride, out _, out var x, out var y, out var z);
                var turning = Vector.AndNot(present, IsZero(x, y, z));
                if (turning == Mask.Zero) continue;
                Turn(turning, x, y, z, rotationFields[(first * 4)..]);
                turned |= Lanes.Bits(turning, lane);
            }

            // Only what changed is marked, so a spinning box that stays in place sends its rotation and nothing else.
            page.MarkChanged(_world.Position, word, moved);
            page.MarkChanged(_world.Rotation, word, turned);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Mask IsZero(Floats x, Floats y, Floats z) =>
        Vector.Equals(x, Floats.Zero) & Vector.Equals(y, Floats.Zero) & Vector.Equals(z, Floats.Zero);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Move(Mask moving, Floats vx, Floats vy, Floats vz, Span<f32> positions)
    {
        var deltaTime = new Floats(_deltaTime);
        Lanes.Load(positions, 4, out var x, out var y, out var z, out var level);
        Lanes.Store(positions, Vector.ConditionalSelect(moving, x + vx * deltaTime, x),
            Vector.ConditionalSelect(moving, y + vy * deltaTime, y), Vector.ConditionalSelect(moving, z + vz * deltaTime, z),
            level);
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
