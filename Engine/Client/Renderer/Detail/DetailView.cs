using System.Numerics;
using Engine.Client.Renderer.Culling;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Shadows;

namespace Engine.Client.Renderer.Detail;

/// <summary>
/// Something that looks at the scene: the camera, or a shadow map or reflection probe to be drawn. Tells how large an error
/// looks to it, where 1 is just not visible.
/// </summary>
public readonly struct DetailView
{
    /// <summary>Nothing looks larger than from here, in metres.</summary>
    private const f32 Nearest = 0.1f;

    private readonly Vector3 _position;
    private readonly f32 _reach; // How far it sees, along each axis.
    private readonly f32 _meshScale;
    private readonly f32 _textureScale;
    private readonly f32 _edgeStretch; // Of textures in the frustum.
    private readonly Frustum _frustum;
    private readonly ShadowCascade? _cascade;

    private DetailView(Vector3 position, f32 reach, f32 meshScale, f32 textureScale, f32 edgeStretch = 1,
        Frustum frustum = default, ShadowCascade? cascade = null) =>
        (_position, _reach, _meshScale, _textureScale, _edgeStretch, _frustum, _cascade) =
        (position, reach, meshScale, textureScale, edgeStretch, frustum, cascade);

    /// <summary>
    /// What is behind it counts too, so that turning around shows nothing blurred. What is in the picture counts for more:
    /// toward the picture's edge, the same angle covers more pixels.
    /// </summary>
    internal static DetailView Camera(in CameraView view, f32 pixelsPerRadian, f32 pixelError)
    {
        var projection = view.ProjectionMatrix;
        // 1 / cos² of the angle to a corner.
        var stretch = 1 + 1 / (projection.M11 * projection.M11) + 1 / (projection.M22 * projection.M22);
        return new DetailView(view.Position, f32.PositiveInfinity, LodScale.Perspective(pixelsPerRadian, pixelError), pixelsPerRadian,
            stretch, new Frustum(view.ViewProjectionMatrix));
    }

    /// <summary>A cube map.</summary>
    public static DetailView Cube(Vector3 position, f32 reach, u32 faceSize, f32 texelError) =>
        new(position, reach, LodScale.CubeFace(faceSize, texelError), LodScale.CubeFace(faceSize, 1));

    public static DetailView Sun(in ShadowCascade cascade, f32 texelError) =>
        new(default, 0, LodScale.Orthographic(cascade.TexelWorldSize, texelError),
            LodScale.Orthographic(cascade.TexelWorldSize, 1), cascade: cascade);

    /// <summary>Whether it sees any of a box.</summary>
    public bool Sees(Vector3 min, Vector3 max)
    {
        if (_cascade is { } cascade) return ShadowCascades.Overlaps(cascade, min, max);
        var away = Vector3.Abs(Vector3.Clamp(_position, min, max) - _position);
        return MathF.Max(away.X, MathF.Max(away.Y, away.Z)) <= _reach;
    }

    /// <summary>
    /// How large an error of a metre in the shape of something in a box looks at most, and a metre of texture. 0 if it
    /// doesn't see the box.
    /// </summary>
    public (f32 Mesh, f32 Texture) Sight(Vector3 min, Vector3 max)
    {
        if (!Sees(min, max)) return default;
        if (_cascade is not null) return (_meshScale, _textureScale);
        var distance = MathF.Max(Vector3.Distance(Vector3.Clamp(_position, min, max), _position), Nearest);
        var texture = _textureScale / distance;
        if (_edgeStretch > 1 && _frustum.Intersects(min, max)) texture *= _edgeStretch;
        return (_meshScale / distance, texture);
    }
}
