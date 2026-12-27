using System.Numerics;

namespace Engine.Client.Renderer.Shadows;

/// <summary>One cascade: what it covers, how to project into its map, and where it was placed.</summary>
/// <param name="ViewProjection">World to the cascade's clip space; System.Numerics order (apply as a row vector).</param>
/// <param name="SplitFar">The view depth, in metres, where the cascade ends and the next begins.</param>
/// <param name="TexelWorldSize">Width of one shadow-map texel in metres.</param>
/// <param name="Centre">The box's centre in the light's rotation-only view space (x and y on the texel grid).</param>
/// <param name="HalfExtent">Half the box's width and height in metres: the padded sphere plus one texel.</param>
/// <param name="DepthHalf">The padded sphere's radius in metres; the box reaches further toward the light.</param>
/// <param name="Radius">The unpadded radius of the sphere around the camera it was placed for.</param>
/// <param name="Direction">The light direction it was placed for.</param>
/// <param name="MapSize">The map size it was placed for.</param>
public readonly record struct ShadowCascade(Matrix4x4 ViewProjection, f32 SplitFar, f32 TexelWorldSize,
    Vector3 Centre, f32 HalfExtent, f32 DepthHalf, f32 Radius, Vector3 Direction, u32 MapSize)
{
    /// <summary>Metres from the box's near plane to its far one.</summary>
    public f32 DepthRange => 2 * DepthHalf + ShadowCascades.CasterReach;
}

/// <summary>
/// Fits stable cascades to the camera: each covers the sphere around the camera that holds its slice of the view
/// frustum whichever way the camera looks, so turning it changes nothing. A sphere around the slice alone would be
/// smaller, by a sixth at a field of view of 75 degrees, but every turn would move it. Cascades move only in whole
/// texels, so shadow edges don't shimmer. A cascade's box is padded by <see cref="SunShadows.CacheMargin"/> and stays
/// where it is while the sphere still fits inside, so its map can be reused frame after frame. The depth range reaches <see cref="CasterReach"/> beyond the
/// sphere toward the light, so receivers know how far their casters are; casters still nearer to the light are kept by the
/// shadow pass (pancaking).
/// </summary>
public static class ShadowCascades
{
    public const i32 MaxCount = 4;

    /// <summary>
    /// How far above a cascade, in metres, casters keep their real depth. A wider soft edge than one from this distance
    /// isn't possible.
    /// </summary>
    public const f32 CasterReach = 100f;

    /// <summary>Where the first cascade starts; the camera's near plane would waste resolution on nothing.</summary>
    public const f32 SplitNear = 0.1f;

    /// <summary>
    /// Updates <paramref name="cascades"/> in place, nearest first, for this frame's camera and returns how many are
    /// in use. A cascade that still holds its slice keeps its placement; the others are placed anew and flagged in
    /// <paramref name="placed"/>, up to <see cref="SunShadows.MaxRedrawsPerFrame"/> cached cascades per frame (most
    /// overdue first, then nearest) so moving cameras or suns do not spike or starve far cascades.
    /// </summary>
    /// <param name="projection">A symmetric perspective projection (System.Numerics, depth 0 to 1).</param>
    /// <param name="lightDirection">The direction the light travels, toward the scene.</param>
    /// <param name="valid">Optional per-cascade cache validity; invalid cascades always place immediately.</param>
    /// <param name="outdated">Optional: cascades to redraw when their turn comes, even if they still hold their slice.</param>
    /// <param name="staleFrames">Optional per-cascade wait counters updated in place to prevent starvation.</param>
    /// <exception cref="ArgumentException">The view matrix can't be inverted or the light direction is zero.</exception>
    public static i32 Update(Matrix4x4 view, Matrix4x4 projection, Vector3 lightDirection, SunShadows settings,
        Span<ShadowCascade> cascades, Span<bool> placed,
        ReadOnlySpan<bool> valid = default, ReadOnlySpan<bool> outdated = default, Span<u32> staleFrames = default)
    {
        if (!Matrix4x4.Invert(view, out var inverseView))
            throw new ArgumentException("The view matrix can't be inverted.", nameof(view));
        if (lightDirection.LengthSquared() < 1e-12f)
            throw new ArgumentException("The light direction is zero.", nameof(lightDirection));

        var count = Math.Clamp((i32)settings.CascadeCount, 1, Math.Min(MaxCount, Math.Min(cascades.Length, placed.Length)));
        var mapSize = Math.Max(settings.MapSize, 16u);
        var farthest = Math.Max(settings.MaxDistance, SplitNear * 2);
        var lambda = Math.Clamp(settings.SplitLambda, 0f, 1f);
        var margin = Math.Max(settings.CacheMargin, 0f);
        var budget = settings.MaxRedrawsPerFrame == 0
            ? count
            : Math.Clamp((i32)settings.MaxRedrawsPerFrame, 1, count);

        // Squared width of the frustum per metre of depth, from its centre line to a corner.
        var cornerSlope = 1f / (projection.M11 * projection.M11) + 1f / (projection.M22 * projection.M22);
        var direction = Vector3.Normalize(lightDirection);
        var up = MathF.Abs(direction.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        // Rotation only: cascades snapped in this space stay on the same texel grid wherever the camera is.
        var lightView = Matrix4x4.CreateLookAt(Vector3.Zero, direction, up);

        var centre = Vector3.Transform(inverseView.Translation, lightView);
        Span<f32> fars = stackalloc f32[count];
        Span<f32> radii = stackalloc f32[count];
        Span<bool> wantsRedraw = stackalloc bool[count];
        var pending = 0;

        for (var i = 0; i < count; i++)
        {
            var share = (i + 1) / (f32)count;
            var uniform = SplitNear + (farthest - SplitNear) * share;
            var logarithmic = SplitNear * MathF.Pow(farthest / SplitNear, share);
            var far = uniform + (logarithmic - uniform) * lambda;
            var radius = far * MathF.Sqrt(1f + cornerSlope); // To the slice's far corners.
            fars[i] = far;
            radii[i] = radius;

            var hasCache = cascades[i].MapSize == mapSize && (valid.IsEmpty || (i < valid.Length && valid[i]));
            if (hasCache && (i >= outdated.Length || !outdated[i]) && Holds(cascades[i], direction, mapSize, far, radius, centre))
            {
                placed[i] = false;
                if (i < staleFrames.Length) staleFrames[i] = 0;
                continue;
            }

            if (!hasCache)
            {
                cascades[i] = Place(lightView, direction, centre, far, radius, margin, mapSize);
                placed[i] = true;
                if (i < staleFrames.Length) staleFrames[i] = 0;
                continue;
            }

            placed[i] = false;
            wantsRedraw[i] = true;
            pending++;
        }

        var toDraw = Math.Min(pending, budget);
        for (var drawn = 0; drawn < toDraw; drawn++)
        {
            var best = -1;
            u32 bestAge = 0;
            for (var i = 0; i < count; i++)
            {
                if (!wantsRedraw[i]) continue;
                var age = i < staleFrames.Length ? staleFrames[i] : 0u;
                if (best < 0 || age > bestAge)
                {
                    best = i;
                    bestAge = age;
                }
            }

            if (best < 0) break;
            wantsRedraw[best] = false;
            cascades[best] = Place(lightView, direction, centre, fars[best], radii[best], margin, mapSize);
            placed[best] = true;
            if (best < staleFrames.Length) staleFrames[best] = 0;
        }

        for (var i = 0; i < count; i++)
            if (wantsRedraw[i] && i < staleFrames.Length) staleFrames[i]++;

        return count;
    }

    private static ShadowCascade Place(Matrix4x4 lightView, Vector3 direction, Vector3 centre, f32 far, f32 radius,
        f32 margin, u32 mapSize)
    {
        // The box is two texels wider than the padded sphere, so snapping it to the texel grid never cuts it.
        var padded = radius * (1f + margin);
        var texel = 2f * padded / (mapSize - 2);
        var halfExtent = texel * mapSize * 0.5f;
        var x = MathF.Floor(centre.X / texel) * texel;
        var y = MathF.Floor(centre.Y / texel) * texel;
        var projectionToMap = Matrix4x4.CreateOrthographicOffCenter(x - halfExtent, x + halfExtent,
            y - halfExtent, y + halfExtent, -centre.Z - padded - CasterReach, -centre.Z + padded);

        return new ShadowCascade(lightView * projectionToMap, far, texel, new Vector3(x, y, centre.Z),
            halfExtent, padded, radius, direction, mapSize);
    }

    /// <summary>Whether a cascade placed earlier still holds this frame's sphere for the same light and settings.</summary>
    private static bool Holds(in ShadowCascade previous, Vector3 direction, u32 mapSize, f32 splitFar, f32 radius,
        Vector3 centre) =>
        previous.MapSize == mapSize && previous.Direction == direction && previous.SplitFar == splitFar &&
        previous.Radius == radius &&
        MathF.Abs(centre.X - previous.Centre.X) + radius <= previous.HalfExtent &&
        MathF.Abs(centre.Y - previous.Centre.Y) + radius <= previous.HalfExtent &&
        MathF.Abs(centre.Z - previous.Centre.Z) + radius <= previous.DepthHalf;

    /// <summary>
    /// Whether anything inside a world-space box can cast into <paramref name="cascade"/>: its footprint overlaps the
    /// map and it isn't wholly beyond the far end. Boxes nearer the light than the cascade still count, since the
    /// shadow pass flattens them onto its near plane.
    /// </summary>
    public static bool Overlaps(in ShadowCascade cascade, Vector3 min, Vector3 max)
    {
        var (low, high) = (new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity));
        for (var corner = 0; corner < 8; corner++)
        {
            var world = new Vector3((corner & 1) == 0 ? min.X : max.X, (corner & 2) == 0 ? min.Y : max.Y,
                (corner & 4) == 0 ? min.Z : max.Z);
            // Orthographic, so w stays 1.
            var clip = Vector3.Transform(world, cascade.ViewProjection);
            (low, high) = (Vector3.Min(low, clip), Vector3.Max(high, clip));
        }

        return high.X >= -1 && low.X <= 1 && high.Y >= -1 && low.Y <= 1 && low.Z <= 1;
    }
}
