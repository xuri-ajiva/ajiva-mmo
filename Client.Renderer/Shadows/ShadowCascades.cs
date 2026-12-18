using System.Numerics;

namespace Client.Renderer.Shadows;

/// <summary>One cascade: what it covers and how to project into its map.</summary>
/// <param name="ViewProjection">World to the cascade's clip space; System.Numerics order (apply as a row vector).</param>
/// <param name="SplitFar">The view depth, in metres, where the cascade ends and the next begins.</param>
/// <param name="TexelWorldSize">Width of one shadow-map texel in metres.</param>
public readonly record struct ShadowCascade(Matrix4x4 ViewProjection, f32 SplitFar, f32 TexelWorldSize);

/// <summary>
/// Fits stable cascades to the camera: each covers the bounding sphere of its slice of the view frustum, so its size
/// doesn't change when the camera turns, and its position moves in whole texels, so shadow edges don't shimmer when
/// the camera moves. Casters between the light and a cascade are kept by the shadow pass (pancaking), so the depth
/// range only has to hold the sphere.
/// </summary>
public static class ShadowCascades
{
    public const i32 MaxCount = 4;

    /// <summary>Where the first cascade starts; the camera's near plane would waste resolution on nothing.</summary>
    public const f32 SplitNear = 0.1f;

    /// <summary>Fills <paramref name="cascades"/> nearest first and returns how many were written.</summary>
    /// <param name="projection">A symmetric perspective projection (System.Numerics, depth 0 to 1).</param>
    /// <param name="lightDirection">The direction the light travels, toward the scene.</param>
    /// <exception cref="ArgumentException">The view matrix can't be inverted or the light direction is zero.</exception>
    public static i32 Compute(Matrix4x4 view, Matrix4x4 projection, Vector3 lightDirection, SunShadows settings,
        Span<ShadowCascade> cascades)
    {
        if (!Matrix4x4.Invert(view, out var inverseView))
            throw new ArgumentException("The view matrix can't be inverted.", nameof(view));
        if (lightDirection.LengthSquared() < 1e-12f)
            throw new ArgumentException("The light direction is zero.", nameof(lightDirection));

        var count = Math.Clamp((i32)settings.CascadeCount, 1, Math.Min(MaxCount, cascades.Length));
        var mapSize = Math.Max(settings.MapSize, 16u);
        var farthest = Math.Max(settings.MaxDistance, SplitNear * 2);
        var lambda = Math.Clamp(settings.SplitLambda, 0f, 1f);

        // Squared width of the frustum per metre of depth, from its centre line to a corner.
        var cornerSlope = 1f / (projection.M11 * projection.M11) + 1f / (projection.M22 * projection.M22);
        var direction = Vector3.Normalize(lightDirection);
        var up = MathF.Abs(direction.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        // Rotation only: cascades snapped in this space stay on the same texel grid wherever the camera is.
        var lightView = Matrix4x4.CreateLookAt(Vector3.Zero, direction, up);

        var near = SplitNear;
        for (var i = 0; i < count; i++)
        {
            var share = (i + 1) / (f32)count;
            var uniform = SplitNear + (farthest - SplitNear) * share;
            var logarithmic = SplitNear * MathF.Pow(farthest / SplitNear, share);
            var far = uniform + (logarithmic - uniform) * lambda;

            // The sphere's centre lies on the view axis, at the depth where near and far corners are equally far.
            var centreDepth = MathF.Min((far + near) * (1f + cornerSlope) * 0.5f, far);
            var radius = MathF.Sqrt(MathF.Max(
                far * far * cornerSlope + (far - centreDepth) * (far - centreDepth),
                near * near * cornerSlope + (centreDepth - near) * (centreDepth - near)));

            // The box is two texels wider than the sphere, so snapping it to the texel grid never cuts the sphere.
            var texel = 2f * radius / (mapSize - 2);
            var halfExtent = texel * mapSize * 0.5f;
            var centre = Vector3.Transform(Vector3.Transform(new Vector3(0, 0, -centreDepth), inverseView), lightView);
            var x = MathF.Floor(centre.X / texel) * texel;
            var y = MathF.Floor(centre.Y / texel) * texel;
            var projectionToMap = Matrix4x4.CreateOrthographicOffCenter(x - halfExtent, x + halfExtent,
                y - halfExtent, y + halfExtent, -centre.Z - radius, -centre.Z + radius);

            cascades[i] = new ShadowCascade(lightView * projectionToMap, far, texel);
            near = far;
        }

        return count;
    }
}
