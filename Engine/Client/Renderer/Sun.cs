using System.Numerics;

namespace Engine.Client.Renderer;

/// <summary>The sun on a fixed daily arc: up at 6:00, highest at noon, down at 18:00.</summary>
/// <param name="TimeOfDay">In hours; before 6 and after 18 the sun gives no light.</param>
/// <param name="SunriseHeading">Where the sun comes up, in degrees around the up axis: 0 is +X, 90 is +Z.</param>
/// <param name="Strength">What clouds let through of its direct light, from 0 to 1.</param>
public sealed record Sun(f32 TimeOfDay = 10.2933f, f32 SunriseHeading = 0f, f32 Strength = 1f)
{
    public const f32 Sunrise = 6f, Sunset = 18f;

    /// <summary>How far the arc leans from straight overhead, so noon shadows keep some length.</summary>
    private const f32 ArcTilt = 0.29145679f; // Radians, atan(0.3).

    /// <summary>Its light at <see cref="ReferenceAirMass"/>, linear.</summary>
    private static readonly Vector3 HighColor = new(2f, 1.9f, 1.8f);

    /// <summary>The air a ray passes at the default time, in multiples of straight down.</summary>
    private const f32 ReferenceAirMass = 1.1573f;

    /// <summary>How much of red, green and blue clear air scatters away per air mass (Rayleigh, at 680, 550, 440 nm).</summary>
    private static readonly Vector3 Extinction = new(0.041f, 0.098f, 0.246f);

    /// <summary>The sun some hours later. Nights are left out: after sunset comes sunrise.</summary>
    public Sun After(f32 hours)
    {
        const f32 day = Sunset - Sunrise;
        var sinceSunrise = (TimeOfDay - Sunrise + hours) % day;
        return this with { TimeOfDay = Sunrise + (sinceSunrise < 0 ? sinceSunrise + day : sinceSunrise) };
    }

    /// <summary>The way to the sun.</summary>
    public Vector3 ToSun
    {
        get
        {
            var (height, along) = MathF.SinCos((TimeOfDay - Sunrise) / (Sunset - Sunrise) * MathF.PI);
            var (lean, up) = MathF.SinCos(ArcTilt);
            var (sin, cos) = MathF.SinCos(f32.DegreesToRadians(SunriseHeading));
            var side = height * lean;
            return new Vector3(along * cos - side * sin, height * up, along * sin + side * cos);
        }
    }

    /// <summary>Its light before any air is in the way, linear.</summary>
    public static Vector3 ColorAboveAir { get; } = HighColor * Vector3.Exp(Extinction * ReferenceAirMass);

    /// <summary>Its light at the ground, linear: redder and weaker the lower it is, none below the horizon.</summary>
    public Vector3 Color
    {
        get
        {
            var sine = ToSun.Y;
            if (sine <= 0) return Vector3.Zero;

            // Kasten and Young, "Revised optical air mass tables and approximation formula" (1989).
            var degrees = f32.RadiansToDegrees(MathF.Asin(MathF.Min(sine, 1f)));
            var airMass = 1f / (sine + 0.50572f * MathF.Pow(degrees + 6.07995f, -1.6364f));
            return HighColor * Vector3.Exp(Extinction * (ReferenceAirMass - airMass)) * Strength;
        }
    }
}
