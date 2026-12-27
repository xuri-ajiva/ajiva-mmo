using System.Numerics;
using System.Runtime.CompilerServices;

namespace Engine.Common.Physics;

/// <summary>
/// A soft constraint's coefficients for one substep length: a spring of <c>hertz</c> with <c>dampingRatio</c>,
/// expressed as Box2D v3's bias rate and mass and impulse scales ("Solver2D: soft step", Catto 2024).
/// </summary>
internal readonly record struct Softness(f32 BiasRate, f32 MassScale, f32 ImpulseScale)
{
    public static Softness Rigid => new(0, 1, 0);

    public static Softness Create(f32 hertz, f32 dampingRatio, f32 h)
    {
        if (hertz <= 0) return Rigid;
        var omega = 2 * MathF.PI * hertz;
        var a1 = 2 * dampingRatio + h * omega;
        var a2 = h * omega * a1;
        var a3 = 1 / (1 + a2);
        return new Softness(omega / a1, a2 * a3, a3);
    }
}

internal struct ContactPoint
{
    /// <summary>From each body's centre of mass to its contact point, world space, fixed for the step.</summary>
    public Vector3 AnchorA, AnchorB;

    /// <summary>The separation minus what the anchors contribute, so it can be updated from how far the bodies moved.</summary>
    public f32 AdjustedSeparation;

    public f32 NormalMass, TangentMass1, TangentMass2;
    public f32 NormalImpulse, TangentImpulse1, TangentImpulse2;
    public f32 MaxNormalImpulse;

    /// <summary>Approach speed along the normal before the step, for restitution.</summary>
    public f32 RelativeVelocity;

    /// <summary>Where the point sits on A in A's frame, to find it again next step for warm starting.</summary>
    public Vector3 LocalAnchorA;
}

[InlineArray(Manifold.MaxPoints)]
internal struct ContactPoints
{
    private ContactPoint _element;
}

internal struct ContactConstraint
{
    public i32 BodyA, BodyB;

    /// <summary>Which of a body's contacts with a mesh this is (the lowest triangle in it); 0 for convex pairs.</summary>
    public i32 Feature;

    public Vector3 Normal, Tangent1, Tangent2;
    public f32 Friction, Restitution;
    public f32 MinSeparation;
    public Softness Softness;
    public i32 Count;
    public ContactPoints Points;
}

/// <summary>
/// The contact phases of a substep. Velocities are read and written on the bodies themselves; static and kinematic
/// bodies have zero inverse mass, so the writes leave them unchanged.
/// </summary>
internal static class ContactSolver
{
    public static void Prepare(Span<ContactConstraint> contacts, Body[] bodies, Softness contactSoftness, Softness staticSoftness)
    {
        foreach (ref var c in contacts)
        {
            ref readonly var a = ref bodies[c.BodyA];
            ref readonly var b = ref bodies[c.BodyB];
            c.Softness = a.InverseMass == 0 || b.InverseMass == 0 ? staticSoftness : contactSoftness;
            for (var i = 0; i < c.Count; i++)
            {
                ref var p = ref c.Points[i];
                var rA = p.AnchorA;
                var rB = p.AnchorB;
                p.NormalMass = EffectiveMass(a, b, rA, rB, c.Normal);
                p.TangentMass1 = EffectiveMass(a, b, rA, rB, c.Tangent1);
                p.TangentMass2 = EffectiveMass(a, b, rA, rB, c.Tangent2);
                p.MaxNormalImpulse = 0;
                p.RelativeVelocity = Vector3.Dot(c.Normal, RelativeVelocity(a.LinearVelocity, a.AngularVelocity, rA,
                    b.LinearVelocity, b.AngularVelocity, rB));
            }
        }
    }

    public static void WarmStart(Span<ContactConstraint> contacts, Body[] bodies)
    {
        foreach (ref var c in contacts)
        {
            ref var a = ref bodies[c.BodyA];
            ref var b = ref bodies[c.BodyB];
            var vA = a.LinearVelocity;
            var wA = a.AngularVelocity;
            var vB = b.LinearVelocity;
            var wB = b.AngularVelocity;
            for (var i = 0; i < c.Count; i++)
            {
                ref readonly var p = ref c.Points[i];
                var impulse = c.Normal * p.NormalImpulse + c.Tangent1 * p.TangentImpulse1 + c.Tangent2 * p.TangentImpulse2;
                Apply(a, b, p.AnchorA, p.AnchorB, impulse, ref vA, ref wA, ref vB, ref wB);
            }

            Store(ref a, ref b, vA, wA, vB, wB);
        }
    }

    /// <summary>
    /// One pass over all contacts. With <paramref name="useBias"/> overlaps are pushed apart softly; without it
    /// (relax) only velocities are fixed, which removes the push-out speed the biased pass added.
    /// </summary>
    /// <summary>
    /// How often the points of one contact are solved again while one of them still changes speed by more than
    /// <see cref="SettledSpeed"/>. One pass solves the points one after another, so in a hard landing the first point
    /// takes all of it and tips the body, which the next substeps never fully take back: a box landing flat bounced off
    /// spinning and sliding. Solving again until the points agree removes that; resting contacts settle in one pass.
    /// </summary>
    private const i32 MaxPointPasses = 8;

    /// <summary>A change of a point's normal speed (m/s) below which a pass counts as settled.</summary>
    private const f32 SettledSpeed = 0.1f;

    public static void Solve(Span<ContactConstraint> contacts, Body[] bodies, f32 inverseH, f32 maxPushOut, bool useBias)
    {
        Span<f32> bias = stackalloc f32[Manifold.MaxPoints];
        Span<f32> massScale = stackalloc f32[Manifold.MaxPoints];
        Span<f32> impulseScale = stackalloc f32[Manifold.MaxPoints];
        foreach (ref var c in contacts)
        {
            ref var a = ref bodies[c.BodyA];
            ref var b = ref bodies[c.BodyB];
            var vA = a.LinearVelocity;
            var wA = a.AngularVelocity;
            var vB = b.LinearVelocity;
            var wB = b.AngularVelocity;
            var dp = b.Center - b.StartCenter - (a.Center - a.StartCenter);
            var dqA = a.Rotation * Quaternion.Conjugate(a.StartRotation);
            var dqB = b.Rotation * Quaternion.Conjugate(b.StartRotation);
            var normal = c.Normal;

            for (var i = 0; i < c.Count; i++)
            {
                ref var p = ref c.Points[i];
                var moved = dp + Vector3.Transform(p.AnchorB, dqB) - Vector3.Transform(p.AnchorA, dqA);
                var separation = Vector3.Dot(moved, normal) + p.AdjustedSeparation;
                (bias[i], massScale[i], impulseScale[i]) = (0, 1, 0);
                if (separation > 0)
                    bias[i] = separation * inverseH; // speculative: may close the gap, no more
                else if (useBias)
                {
                    bias[i] = MathF.Max(c.Softness.BiasRate * separation, -maxPushOut);
                    massScale[i] = c.Softness.MassScale;
                    impulseScale[i] = c.Softness.ImpulseScale;
                }
            }

            for (var pass = 0; pass < MaxPointPasses; pass++)
            {
                var settled = true;
                for (var i = 0; i < c.Count; i++)
                {
                    ref var p = ref c.Points[i];
                    var vn = Vector3.Dot(RelativeVelocity(vA, wA, p.AnchorA, vB, wB, p.AnchorB), normal);
                    var impulse = -p.NormalMass * massScale[i] * (vn + bias[i]) - impulseScale[i] * p.NormalImpulse;
                    var total = MathF.Max(p.NormalImpulse + impulse, 0);
                    impulse = total - p.NormalImpulse;
                    p.NormalImpulse = total;
                    p.MaxNormalImpulse = MathF.Max(p.MaxNormalImpulse, impulse);
                    Apply(a, b, p.AnchorA, p.AnchorB, normal * impulse, ref vA, ref wA, ref vB, ref wB);
                    settled &= MathF.Abs(impulse) <= SettledSpeed * p.NormalMass;
                }

                if (settled || c.Count == 1) break;
            }

            for (var i = 0; i < c.Count; i++)
            {
                ref var p = ref c.Points[i];
                var limit = c.Friction * p.NormalImpulse;
                Friction(a, b, ref p, c.Tangent1, p.TangentMass1, ref p.TangentImpulse1, limit, ref vA, ref wA, ref vB, ref wB);
                Friction(a, b, ref p, c.Tangent2, p.TangentMass2, ref p.TangentImpulse2, limit, ref vA, ref wA, ref vB, ref wB);
            }

            Store(ref a, ref b, vA, wA, vB, wB);
        }
    }

    /// <summary>Bounces, after the substeps: points that approached fast and were pushed get their approach speed reflected.</summary>
    public static void ApplyRestitution(Span<ContactConstraint> contacts, Body[] bodies, f32 threshold)
    {
        foreach (ref var c in contacts)
        {
            if (c.Restitution == 0) continue;
            ref var a = ref bodies[c.BodyA];
            ref var b = ref bodies[c.BodyB];
            var vA = a.LinearVelocity;
            var wA = a.AngularVelocity;
            var vB = b.LinearVelocity;
            var wB = b.AngularVelocity;
            for (var pass = 0; pass < MaxPointPasses; pass++)
            {
                var settled = true;
                for (var i = 0; i < c.Count; i++)
                {
                    ref var p = ref c.Points[i];
                    if (p.RelativeVelocity > -threshold || p.MaxNormalImpulse == 0) continue;
                    var vn = Vector3.Dot(RelativeVelocity(vA, wA, p.AnchorA, vB, wB, p.AnchorB), c.Normal);
                    var impulse = -p.NormalMass * (vn + c.Restitution * p.RelativeVelocity);
                    var total = MathF.Max(p.NormalImpulse + impulse, 0);
                    impulse = total - p.NormalImpulse;
                    p.NormalImpulse = total;
                    Apply(a, b, p.AnchorA, p.AnchorB, c.Normal * impulse, ref vA, ref wA, ref vB, ref wB);
                    settled &= MathF.Abs(impulse) <= SettledSpeed * p.NormalMass;
                }

                if (settled) break;
            }

            Store(ref a, ref b, vA, wA, vB, wB);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Friction(in Body a, in Body b, ref ContactPoint p, Vector3 tangent, f32 mass, ref f32 accumulated,
        f32 limit, ref Vector3 vA, ref Vector3 wA, ref Vector3 vB, ref Vector3 wB)
    {
        var vt = Vector3.Dot(RelativeVelocity(vA, wA, p.AnchorA, vB, wB, p.AnchorB), tangent);
        var total = Math.Clamp(accumulated - mass * vt, -limit, limit);
        var impulse = total - accumulated;
        accumulated = total;
        Apply(a, b, p.AnchorA, p.AnchorB, tangent * impulse, ref vA, ref wA, ref vB, ref wB);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 RelativeVelocity(Vector3 vA, Vector3 wA, Vector3 rA, Vector3 vB, Vector3 wB, Vector3 rB) =>
        vB + Vector3.Cross(wB, rB) - vA - Vector3.Cross(wA, rA);

    /// <summary>Applies <paramref name="impulse"/> to B and its opposite to A.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Apply(in Body a, in Body b, Vector3 rA, Vector3 rB, Vector3 impulse, ref Vector3 vA, ref Vector3 wA,
        ref Vector3 vB, ref Vector3 wB)
    {
        vA -= impulse * a.InverseMass;
        wA -= a.InverseInertiaWorld.Transform(Vector3.Cross(rA, impulse));
        vB += impulse * b.InverseMass;
        wB += b.InverseInertiaWorld.Transform(Vector3.Cross(rB, impulse));
    }

    private static void Store(ref Body a, ref Body b, Vector3 vA, Vector3 wA, Vector3 vB, Vector3 wB)
    {
        if (a.InverseMass > 0)
        {
            a.LinearVelocity = vA;
            a.AngularVelocity = wA;
        }

        if (b.InverseMass > 0)
        {
            b.LinearVelocity = vB;
            b.AngularVelocity = wB;
        }
    }

    private static f32 EffectiveMass(in Body a, in Body b, Vector3 rA, Vector3 rB, Vector3 direction)
    {
        var rnA = Vector3.Cross(rA, direction);
        var rnB = Vector3.Cross(rB, direction);
        var k = a.InverseMass + b.InverseMass + Vector3.Dot(rnA, a.InverseInertiaWorld.Transform(rnA)) +
                Vector3.Dot(rnB, b.InverseInertiaWorld.Transform(rnB));
        return k > 0 ? 1 / k : 0;
    }
}
