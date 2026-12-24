using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment

/// <summary>
/// Base colors that are calculated from where a surface is in the world instead of read from a texture
/// (<see cref="Common.Assets.SurfacePattern"/>). Patterns lie flat on the world, seen from above.
/// </summary>
[GenerateWgsl]
public static partial class SurfacePatterns
{
    /// <summary>What to multiply the base color with; white without a pattern.</summary>
    /// <param name="scale">Units of the pattern per metre.</param>
    /// <param name="right">How far the position moves to the next pixel on the right, and <paramref name="below"/> to that below.</param>
    public static vec3 PatternColor(u32 pattern, f32 scale, vec3 position, vec3 right, vec3 below)
    {
        if (pattern == 1u)
        {
            var pixel = 0.5f * (length(vec2(right.x, right.z)) + length(vec2(below.x, below.z)));
            return Mandelbrot(vec2(position.x, position.z) * scale, pixel * scale);
        }

        return vec3(1.0f);
    }

    /// <summary>
    /// The Mandelbrot set around c = i, where it looks the same however near one gets: 4 * sqrt(2) times nearer is the
    /// same picture turned by 45 degrees.
    /// </summary>
    /// <param name="offset">c - i. The iteration follows only how far it strays from the orbit of i, which is known
    /// exactly, so an offset too small to add to 1 still counts.</param>
    /// <param name="pixel">How much of the plane a pixel covers. What is finer than that fades into the set.</param>
    public static vec3 Mandelbrot(vec2 offset, f32 pixel)
    {
        const u32 iterations = 256u;
        var inside = vec3(0.005f, 0.005f, 0.01f);
        var astray = vec2(0.0f, 0.0f);
        var z = vec2(0.0f, 0.0f);
        // How fast z moves with c.
        var slope = vec2(0.0f, 0.0f);
        var step = 0u;
        for (var i = 0u; i < iterations; i++)
        {
            slope = 2.0f * ComplexProduct(z, slope) + vec2(1.0f, 0.0f);
            astray = ComplexProduct(2.0f * OrbitOfI(step) + astray, astray) + offset;
            step = step + 1u;
            z = OrbitOfI(step) + astray;
            var size = dot(z, z);
            if (size > 256.0f)
            {
                var distance = 0.5f * sqrt(size) * log(size) / length(slope);
                var smoothed = f32(i) - log2(0.5f * log2(size));
                var color = 0.5f + 0.5f * cos(vec3(3.0f, 3.6f, 4.0f) + 0.15f * smoothed);
                return mix(inside, color, clamp(distance / max(pixel, 1e-30f), 0.0f, 1.0f));
            }

            // The pixel holds points that end up all over the plane.
            if (length(slope) * pixel > 64.0f)
            {
                return inside;
            }

            // Nearer to 0, where the orbit starts, than to where the orbit is: start over from there.
            if (size < dot(astray, astray))
            {
                astray = z;
                step = 0u;
            }
        }

        return inside;
    }

    /// <summary>What 0 becomes after so many steps of z * z + i: 0, i, -1 + i, -i, -1 + i, -i, ...</summary>
    public static vec2 OrbitOfI(u32 step)
    {
        if (step == 0u)
        {
            return vec2(0.0f, 0.0f);
        }

        if (step == 1u)
        {
            return vec2(0.0f, 1.0f);
        }

        if ((step & 1u) == 0u)
        {
            return vec2(-1.0f, 1.0f);
        }

        return vec2(0.0f, -1.0f);
    }

    public static vec2 ComplexProduct(vec2 a, vec2 b)
    {
        return vec2(a.x * b.x - a.y * b.y, a.x * b.y + a.y * b.x);
    }
}
