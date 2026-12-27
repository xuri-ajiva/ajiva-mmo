using System.Numerics;

namespace Engine.Common.Core.Assets.Generation;

/// <summary>
/// What generators use instead of <see cref="MathF"/> for angles. The platform's sine differs in its last bits between
/// Windows, Linux, ARM and the browser. Adding, subtracting, multiplying, dividing and square roots don't: IEEE 754
/// says exactly what they give, and .NET fuses none of them by itself.
/// </summary>
public static class GeneratorMath
{
    /// <summary>Turned around the vertical axis.</summary>
    public static Quaternion Yaw(f32 degrees)
    {
        var (sin, cos) = SinCos(degrees / 2);
        return new Quaternion(0, sin, 0, cos);
    }

    public static (f32 Sin, f32 Cos) SinCos(f32 degrees)
    {
        // The nearest quarter turn, and at most an eighth of a turn from there.
        var quarters = Math.Floor(degrees / 90.0 + 0.5);
        var x = (degrees - quarters * 90) * (Math.PI / 180);
        var square = x * x;
        var sin = x * (1 - square / 6 * (1 - square / 20 * (1 - square / 42 * (1 - square / 72 * (1 - square / 110)))));
        var cos = 1 - square / 2 * (1 - square / 12 * (1 - square / 30 * (1 - square / 56 * (1 - square / 90))));
        return ((i64)quarters & 3) switch
        {
            0 => ((f32)sin, (f32)cos),
            1 => ((f32)cos, -(f32)sin),
            2 => (-(f32)sin, -(f32)cos),
            _ => (-(f32)cos, (f32)sin),
        };
    }
}
