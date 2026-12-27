using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment

/// <summary>What a pattern makes of a surface.</summary>
[GenerateWgsl]
public partial struct PatternedSurface(
    // Multiplied with the base color; white without a pattern.
    vec3 color,
    // Multiplied with the roughness.
    f32 roughness,
    // In the world, bent by the pattern.
    vec3 normal
);

/// <summary>
/// Surfaces that are calculated from where they are in the world instead of read from textures
/// (<see cref="Engine.Common.Core.Assets.SurfacePattern"/>). Those of the ground lie flat on the world, seen from above. What is finer
/// than a pixel fades into its average.
/// </summary>
[GenerateWgsl]
public static partial class SurfacePatterns
{
    /// <param name="scale">Units of the pattern per metre; natural ones are life-size at 1.</param>
    /// <param name="wetness">From 0 to 1; only natural patterns get wet: darker, and smooth where water stands.</param>
    /// <param name="right">How far the position moves to the next pixel on the right, and <paramref name="below"/> to that below.</param>
    /// <param name="toViewer">From the position to the camera.</param>
    /// <param name="plain">Whether averages are enough for natural patterns, for what covers only a part of a pixel.</param>
    public static PatternedSurface PatternAt(u32 pattern, f32 scale, f32 wetness, vec3 position, vec3 normal, vec3 right, vec3 below,
        vec3 toViewer, bool plain)
    {
        // So large that no detail is left.
        const f32 plainPixel = 1000.0f;
        if (pattern == 0u)
        {
            return new PatternedSurface(vec3(1.0f), 1.0f, normal);
        }

        var pixelRight = length(vec2(right.x, right.z));
        var pixelBelow = length(vec2(below.x, below.z));
        if (pattern == 1u)
        {
            return new PatternedSurface(Mandelbrot(vec2(position.x, position.z) * scale, 0.5f * (pixelRight + pixelBelow) * scale), 1.0f, normal);
        }

        // Seen flat, a pixel is much longer than wide. Its length alone would blur too much.
        var pixel = select(mix(min(pixelRight, pixelBelow), max(pixelRight, pixelBelow), 0.6f) * scale, plainPixel, plain);
        var ground = vec2(position.x, position.z) * scale;
        if (pattern == 2u)
        {
            return Asphalt(ground, pixel, wetness, normal);
        }

        if (pattern == 3u)
        {
            var longest = vec2(right.x, right.z) * scale;
            if (pixelBelow > pixelRight)
            {
                longest = vec2(below.x, below.z) * scale;
            }

            return GravelAlong(ground, longest, select(min(pixelRight, pixelBelow) * scale, plainPixel, plain), wetness, normal, toViewer);
        }

        if (pattern == 4u)
        {
            return Litter(ground, pixel, wetness, normal);
        }

        if (pattern == 5u)
        {
            return Meadow(ground, pixel, wetness, normal);
        }

        return Bark(position * scale, select(max(length(right), length(below)) * scale, plainPixel, plain), wetness, normal);
    }

    /// <summary>Three numbers from 0 to 1 for each cell of a grid.</summary>
    public static vec3 CellRandom(vec2 cell)
    {
        // Hoskins, "Hash without Sine". Repeats every 1024 cells, because floats get too coarse for it far out.
        var at = cell - floor(cell / 1024.0f) * 1024.0f + 0.5f;
        var p = fract(vec3(at.x, at.y, at.x) * vec3(0.1031f, 0.1030f, 0.0973f));
        p = p + dot(p, vec3(p.y, p.x, p.z) + 33.33f);
        return fract((vec3(p.x, p.x, p.y) + vec3(p.y, p.z, p.z)) * vec3(p.z, p.y, p.x));
    }

    /// <summary>Smooth noise from 0 to 1.</summary>
    public static f32 Noise(vec2 position)
    {
        var corner = floor(position);
        var t = position - corner;
        var s = t * t * (3.0f - 2.0f * t);
        return mix(mix(CellRandom(corner).x, CellRandom(corner + vec2(1.0f, 0.0f)).x, s.x),
            mix(CellRandom(corner + vec2(0.0f, 1.0f)).x, CellRandom(corner + vec2(1.0f, 1.0f)).x, s.x), s.y);
    }

    /// <summary>Three sizes of noise from 0 to 1, each turned so that the grids they are made on don't show.</summary>
    public static f32 Uneven(vec2 position)
    {
        var second = vec2(position.x * 0.8f - position.y * 0.6f, position.x * 0.6f + position.y * 0.8f) * 2.3f + 5.0f;
        var third = vec2(second.x * 0.6f - second.y * 0.8f, second.x * 0.8f + second.y * 0.6f) * 2.7f + 9.0f;
        return Noise(vec2(position.x * 0.92f + position.y * 0.39f, position.y * 0.92f - position.x * 0.39f)) * 0.5f +
               Noise(second) * 0.32f + Noise(third) * 0.18f;
    }

    /// <summary>Smooth noise from 0 to 1 in space, as slices of <see cref="Noise"/>.</summary>
    public static f32 NoiseInSpace(vec3 position)
    {
        var slice = floor(position.y);
        var t = position.y - slice;
        var place = vec2(position.x, position.z);
        var apart = vec2(37.0f, 17.0f);
        return mix(Noise(place + apart * slice), Noise(place + apart * (slice + 1.0f)), t * t * (3.0f - 2.0f * t));
    }

    /// <summary><see cref="Noise"/>, and in yz how fast it changes.</summary>
    public static vec3 NoiseAndSlope(vec2 position)
    {
        var corner = floor(position);
        var t = position - corner;
        var s = t * t * (3.0f - 2.0f * t);
        var a = CellRandom(corner).x;
        var b = CellRandom(corner + vec2(1.0f, 0.0f)).x;
        var c = CellRandom(corner + vec2(0.0f, 1.0f)).x;
        var d = CellRandom(corner + vec2(1.0f, 1.0f)).x;
        var above = mix(a, b, s.x);
        var below = mix(c, d, s.x);
        var steep = 6.0f * t * (1.0f - t);
        return vec3(mix(above, below, s.y), steep.x * mix(b - a, d - c, s.y), steep.y * (below - above));
    }

    /// <summary><see cref="NoiseInSpace"/>, and in yzw how fast it changes.</summary>
    public static vec4 NoiseAndSlopeInSpace(vec3 position)
    {
        var slice = floor(position.y);
        var t = position.y - slice;
        var s = t * t * (3.0f - 2.0f * t);
        var place = vec2(position.x, position.z);
        var apart = vec2(37.0f, 17.0f);
        var lower = NoiseAndSlope(place + apart * slice);
        var upper = NoiseAndSlope(place + apart * (slice + 1.0f));
        var both = mix(lower, upper, s);
        return vec4(both.x, both.y, 6.0f * t * (1.0f - t) * (upper.x - lower.x), both.z);
    }

    /// <summary>
    /// Stones that fill the plane, one per cell of a grid: the way to the middle of the one there in xy, how far it is
    /// to its edge in z, and a random number of its own in w.
    /// </summary>
    public static vec4 Stones(vec2 position)
    {
        var cell = floor(position);
        var nearest = vec4(0.0f, 0.0f, 8.0f, 0.0f);
        var second = 8.0f;
        for (var y = -1.0f; y <= 1.0f; y += 1.0f)
        {
            for (var x = -1.0f; x <= 1.0f; x += 1.0f)
            {
                var other = cell + vec2(x, y);
                var random = CellRandom(other);
                var toMiddle = other + 0.1f + 0.8f * vec2(random.x, random.y) - position;
                var distance = length(toMiddle);
                if (distance < nearest.z)
                {
                    second = nearest.z;
                    nearest = vec4(toMiddle, distance, random.z);
                }
                else
                {
                    second = min(second, distance);
                }
            }
        }

        return vec4(nearest.x, nearest.y, second - nearest.z, nearest.w);
    }

    /// <summary>How much of something that is <paramref name="size"/> large still shows at a pixel size.</summary>
    public static f32 Resolved(f32 size, f32 pixel)
    {
        var share = pixel / size;
        return max(exp(-share * share) * 1.04f - 0.04f, 0.0f);
    }

    /// <summary>Tar with crushed stone in it, some of it light. Water stands in shallow dips.</summary>
    public static PatternedSurface Asphalt(vec2 at, f32 pixel, f32 wetness, vec3 normal)
    {
        const f32 grain = 0.009f;
        const f32 chip = 0.027f;
        var film = wetness * smoothstep(0.05f, 1.0f, Uneven(at * 0.33f));
        var tone = 0.8f + 0.4f * Noise(at * 0.6f + 11.0f);

        var fine = Resolved(grain, pixel);
        var color = vec3(tone);
        var tilt = vec2(0.0f, 0.0f);
        if (fine > 0.0f)
        {
            var stone = Stones(at / grain);
            var lightness = (0.55f + 0.9f * stone.w) * mix(0.78f, 1.08f, smoothstep(0.0f, 0.3f, stone.z));
            color = color * mix(1.0f, lightness, fine);
            tilt = -vec2(stone.x, stone.y) * 0.9f * fine;
        }

        var coarse = Resolved(chip, pixel);
        if (coarse > 0.0f)
        {
            var place = vec2(at.x * 0.86f - at.y * 0.51f, at.x * 0.51f + at.y * 0.86f) / chip;
            // Every other row starts half a cell further on, and small chips have room to move, so no rows show.
            place = place + vec2(0.5f * (floor(place.y) - 2.0f * floor(place.y * 0.5f)), 0.0f);
            var cell = floor(place);
            var random = CellRandom(cell + 71.0f);
            var radius = 0.04f + 0.13f * random.z * random.z;
            var fromMiddle = place - cell - 0.5f - (vec2(random.x, random.y) - 0.5f) * (0.9f - 2.0f * radius);
            // Chips are cornered, not round.
            var around = length(fromMiddle) * (1.0f + 0.7f * (Noise(fromMiddle * 5.0f + random.x * 50.0f) - 0.5f));
            var kind = CellRandom(cell + 191.0f);
            var shows = step(0.62f, kind.x) * coarse * (1.0f - smoothstep(radius - 0.05f, radius + 0.03f + pixel / chip, around));
            var warm = mix(vec3(0.95f, 1.0f, 1.08f), vec3(1.5f, 0.95f, 0.75f), step(0.9f, kind.y));
            color = mix(color, warm * (1.2f + 2.4f * kind.z * kind.z), shows);
        }

        // Wet stone is darker, because light that gets in hardly finds out again.
        color = color * mix(1.0f, 0.62f, wetness);
        var bumps = (1.0f - film) * mix(0.35f, 0.03f, wetness);
        var bent = normalize(normal + vec3(tilt.x, 0.0f, tilt.y) * bumps);
        var dull = mix(0.9f, 0.23f, wetness);
        // Bumps too small to see spread reflections instead.
        var rough = sqrt(dull * dull + bumps * bumps * 0.35f * (1.0f - fine));
        return new PatternedSurface(color, mix(rough, 0.15f, film), bent);
    }

    /// <summary>
    /// <see cref="Gravel"/> in a pixel that is longer than wide. Looked up at several places along it, stones show about
    /// as far away as they do from above.
    /// </summary>
    /// <param name="longest">The pixel's longer side, on the ground.</param>
    /// <param name="width">Of its shorter side.</param>
    public static PatternedSurface GravelAlong(vec2 at, vec2 longest, f32 width, f32 wetness, vec3 normal, vec3 toViewer)
    {
        const f32 most = 6.0f;
        const f32 stone = 0.028f;
        var height = length(longest);
        // One place is enough for each half stone, and where none show.
        var places = select(clamp(ceil(height / max(width, stone * 0.5f)), 1.0f, most), 1.0f, width > 2.0f * stone);
        var pixel = max(width, height / places);
        var color = vec3(0.0f);
        var bent = vec3(0.0f);
        var rough = 0.0f;
        for (var i = 0.0f; i < places; i += 1.0f)
        {
            var part = Gravel(at + longest * ((i + 0.5f) / places - 0.5f), pixel, wetness, normal);
            color += part.Color;
            bent += part.Normal;
            rough += part.Roughness;
        }

        // Seen flat, stones show the sides that face the viewer. The average of many has to lean that way, or it would
        // be darker in the viewer's own light than the stones close by.
        var hidden = 1.0f - Resolved(stone, pixel);
        var across = vec2(toViewer.x, toViewer.z);
        var away = max(length(across), 1e-4f);
        var lean = 0.12f * exp(-3.5f * abs(toViewer.y) / away) * hidden;
        var leaning = bent / places + vec3(across.x, 0.0f, across.y) * (lean / away);
        return new PatternedSurface(color / places, rough / places, normalize(leaning));
    }

    /// <summary>Loose crushed stone.</summary>
    public static PatternedSurface Gravel(vec2 at, f32 pixel, f32 wetness, vec3 normal)
    {
        const f32 size = 0.028f;
        var tone = 0.75f + 0.5f * Noise(at * 1.7f);
        // Of the stones below.
        var average = vec3(0.846f, 0.827f, 0.815f);
        var color = vec3(tone * 0.8f);
        var tilt = vec2(0.0f, 0.0f);
        var shown = Resolved(size, pixel);
        if (shown <= 0.0f)
        {
            color = color * average;
        }
        else
        {
            // Bent a little, so edges are not straight.
            var bend = vec2(Noise(at * 60.0f), Noise(at * 60.0f + 31.0f)) - 0.5f;
            var stone = Stones(at / size + bend * 0.5f);
            var small = Stones(at / (size * 0.36f) + 13.0f);
            // Some lie deeper in the grit than others, so that they don't look laid.
            var sunk = Noise(at * 47.0f + 53.0f);
            var top = smoothstep(0.02f + 0.3f * sunk, 0.3f + 0.35f * sunk, stone.z);
            var kind = fract(stone.w * 17.31f);
            var big = (0.6f + 0.6f * stone.w) * (0.75f + 0.45f * smoothstep(0.1f, 0.6f, stone.z)) * mix(vec3(0.92f, 0.98f, 1.08f), vec3(1.12f, 1.0f, 0.86f), kind);
            var grit = vec3(0.3f + 0.55f * small.w) * smoothstep(-0.05f, 0.4f, small.z);
            color = color * mix(average, mix(grit, big, top) * 1.45f, shown);
            // Each stone lies its own way.
            var way = vec2(stone.w, kind) * 2.0f - 1.0f;
            tilt = (way * 0.5f - vec2(stone.x, stone.y) * 0.8f) * shown * top;
        }

        color = color * mix(1.0f, 0.6f, wetness);
        return new PatternedSurface(color, mix(0.95f, mix(0.75f, 0.5f, shown), wetness), normalize(normal + vec3(tilt.x, 0.0f, tilt.y)));
    }

    /// <summary>Fallen leaves over each other, on soil.</summary>
    public static PatternedSurface Litter(vec2 at, f32 pixel, f32 wetness, vec3 normal)
    {
        const f32 leaf = 0.055f;
        var cover = Noise(at * 0.8f) * 0.6f + Noise(at * 3.1f) * 0.4f;
        var average = mix(vec3(0.55f, 0.5f, 0.42f), vec3(0.92f, 0.8f, 0.7f), smoothstep(0.25f, 0.6f, cover));
        var color = average;
        var tilt = vec2(0.0f, 0.0f);
        var shown = Resolved(leaf, pixel);
        if (shown > 0.0f)
        {
            var bend = vec2(Noise(at * 23.0f), Noise(at * 23.0f + 31.0f)) - 0.5f;
            var lower = Stones(at / leaf + bend * 0.7f);
            var turned = vec2(at.x * 0.8f - at.y * 0.6f, at.x * 0.6f + at.y * 0.8f);
            var upper = Stones(turned / (leaf * 1.25f) + bend * 0.7f + 7.0f);
            var onTop = step(0.45f, upper.w) * smoothstep(0.02f, 0.07f, upper.z);
            var way = mix(lower, upper, onTop);
            var hue = fract(way.w * 23.7f);
            var pale = step(0.86f, fract(way.w * 71.3f));
            var tint = mix(mix(vec3(0.7f, 0.64f, 0.58f), vec3(1.45f, 1.05f, 0.82f), hue * hue), vec3(1.7f, 1.6f, 1.45f), pale);
            // The shadow under the edges.
            var shade = smoothstep(-0.02f, 0.3f, way.z) * 0.5f + 0.5f;
            var leaves = tint * (0.6f + 0.7f * way.w) * shade;
            var soil = vec3(0.42f, 0.38f, 0.33f) * (0.6f + 0.8f * Noise(at * 90.0f));
            var there = smoothstep(0.4f, 0.46f, cover + 0.5f * (way.w - 0.5f));
            color = mix(average, mix(soil, leaves, there), shown);
            tilt = ((vec2(way.w, hue) - 0.5f) * 0.9f - vec2(way.x, way.y) * 0.25f) * shown * there;
        }

        color = color * mix(1.0f, 0.65f, wetness);
        return new PatternedSurface(color, mix(0.95f, 0.45f, wetness), normalize(normal + vec3(tilt.x, 0.0f, tilt.y)));
    }

    /// <summary>Short grass, partly withered, with the soil showing through.</summary>
    public static PatternedSurface Meadow(vec2 at, f32 pixel, f32 wetness, vec3 normal)
    {
        var wide = Uneven(at * 0.21f);
        var green = vec3(0.84f, 1.02f, 0.72f);
        var straw = vec3(1.25f, 1.1f, 0.95f);
        var color = mix(green, straw, smoothstep(0.35f, 0.65f, wide));
        color = color * (0.8f + 0.4f * mix(0.5f, Noise(at * 7.0f), Resolved(0.14f, pixel)));
        var shown = Resolved(0.02f, pixel);
        if (shown > 0.0f)
        {
            // Blades lie in tufts, each in a direction of its own.
            var bend = vec2(Noise(at * 31.0f), Noise(at * 31.0f + 17.0f)) - 0.5f;
            var tuft = Stones(at * 17.0f + bend * 0.9f);
            var turn = tuft.w * 6.2831853f + bend.x * 1.6f;
            var along = vec2(cos(turn), sin(turn));
            var blades = Noise(vec2(dot(at, along) * 34.0f, dot(at, vec2(-along.y, along.x)) * 260.0f));
            var deep = smoothstep(0.0f, 0.5f, tuft.z);
            color = color * mix(1.0f, (0.35f + 1.1f * blades) * (0.75f + 0.4f * deep), shown);
        }

        color = color * mix(1.0f, 0.75f, wetness);
        return new PatternedSurface(color, mix(0.95f, 0.7f, wetness), normal);
    }

    /// <summary>How far the bark of a standing trunk sticks out, from 0 to 1, and in yzw how fast that changes per metre.</summary>
    public static vec4 BarkHeight(vec3 at)
    {
        var wide = vec3(17.0f, 2.3f, 17.0f);
        var narrow = vec3(60.0f, 13.0f, 60.0f);
        var ridges = NoiseAndSlopeInSpace(at * wide);
        var cracks = NoiseAndSlopeInSpace(at * narrow);
        var side = ridges.x * 2.0f - 1.0f;
        // The bottom of a furrow is round.
        var turn = side / max(abs(side), 0.1f);
        return vec4(abs(side) * 0.7f + 0.3f * cracks.x, ridges.yzw * wide * (1.4f * turn) + cracks.yzw * narrow * 0.3f);
    }

    /// <summary>Furrowed bark with a film of algae, on trunks that stand upright.</summary>
    public static PatternedSurface Bark(vec3 at, f32 pixel, f32 wetness, vec3 normal)
    {
        const f32 depth = 0.0088f;
        var algae = smoothstep(0.5f, 0.75f, NoiseInSpace(at * vec3(1.9f, 0.7f, 1.9f)));
        var tint = mix(vec3(1.0f, 0.97f, 0.95f), vec3(0.9f, 1.08f, 0.8f), algae);
        var shown = Resolved(0.05f, pixel);
        var height = 0.5f;
        var bent = normal;
        if (shown > 0.0f)
        {
            var there = BarkHeight(at);
            var slope = there.yzw - normal * dot(there.yzw, normal);
            bent = normalize(normal - slope * (depth * shown));
            height = mix(0.5f, there.x, shown);
        }

        var color = tint * (0.45f + 1.1f * height) * mix(1.0f, 0.6f, wetness);
        return new PatternedSurface(color, mix(0.95f, 0.55f, wetness), bent);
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
