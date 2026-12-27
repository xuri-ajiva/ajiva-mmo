namespace Engine.Client.Renderer;

/// <summary>How coarse meshes may get, see <see cref="Engine.Common.Core.Assets.CookedMeshlet"/>.</summary>
/// <param name="PixelError">
/// How far a surface may be from the original in the picture, in pixels. 0 draws every mesh in full.
/// </param>
/// <param name="ShadowTexelError">The same in shadow maps and reflection probes, in their texels.</param>
public sealed record MeshDetail(f32 PixelError = 0.5f, f32 ShadowTexelError = 1f);

/// <summary>
/// How much detail a view needs: errors up to distance / scale go unseen in it, or up to 1 / scale at any distance if
/// it is orthographic.
/// </summary>
public static class LodScale
{
    /// <summary>Every mesh in full. Finite, because shaders can't rely on infinity.</summary>
    public const f32 Full = 1e12f;

    /// <param name="pixelsPerRadian">In the middle of the view.</param>
    /// <param name="pixelError">0 for full detail.</param>
    public static f32 Perspective(f32 pixelsPerRadian, f32 pixelError) =>
        pixelError > 0 ? MathF.Min(pixelsPerRadian / pixelError, Full) : Full;

    /// <param name="pixelSize">In the world.</param>
    /// <param name="pixelError">0 for full detail.</param>
    public static f32 Orthographic(f32 pixelSize, f32 pixelError) =>
        pixelError > 0 ? MathF.Min(1 / (pixelSize * pixelError), Full) : Full;

    /// <summary>For one face of a cube map.</summary>
    public static f32 CubeFace(u32 faceSize, f32 pixelError) => Perspective(faceSize / 2f, pixelError);
}
