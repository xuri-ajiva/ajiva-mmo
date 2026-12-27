using System.Numerics;
using Engine.Client.Renderer.PbrRenderer;

namespace Engine.Editor.Workspace;

/// <summary>Where points of the world are on the screen, for what is drawn over the viewport and clicked there.</summary>
/// <param name="Min">The top left corner of the picture, in pixels.</param>
/// <param name="Size">Of the picture, in pixels.</param>
public readonly record struct ViewportProjection(CameraView View, Vector2 Min, Vector2 Size)
{
    /// <summary>Metres in front of the camera from which on lines are drawn.</summary>
    private const f32 Near = 0.05f;

    /// <summary>False for a point behind the camera.</summary>
    public bool TryProject(Vector3 world, out Vector2 screen) => TryProject(ToClip(world), out screen);

    /// <summary>Cuts off the part of a line that is behind the camera. False if that is all of it.</summary>
    public bool TryProject(Vector3 from, Vector3 to, out Vector2 fromScreen, out Vector2 toScreen)
    {
        // The projection's w is the distance along the view direction.
        var (a, b) = (ToClip(from), ToClip(to));
        (fromScreen, toScreen) = (default, default);
        if (a.W < Near && b.W < Near) return false;
        if (a.W < Near) a = Vector4.Lerp(a, b, (Near - a.W) / (b.W - a.W));
        else if (b.W < Near) b = Vector4.Lerp(b, a, (Near - b.W) / (a.W - b.W));
        return TryProject(a, out fromScreen) && TryProject(b, out toScreen);
    }

    /// <summary>The direction from the camera through a pixel.</summary>
    public Vector3 RayThrough(Vector2 screen)
    {
        var at = (screen - Min) / Vector2.Max(Size, Vector2.One);
        var (forward, right, up) = View.Rays;
        return Vector3.Normalize(forward + right * (at.X * 2 - 1) + up * (1 - at.Y * 2));
    }

    public static f32 DistanceToSegment(Vector2 point, Vector2 from, Vector2 to)
    {
        var line = to - from;
        var lengthSquared = line.LengthSquared();
        if (lengthSquared < 1e-4f) return Vector2.Distance(point, from);
        return Vector2.Distance(point, from + line * Math.Clamp(Vector2.Dot(point - from, line) / lengthSquared, 0, 1));
    }

    private Vector4 ToClip(Vector3 world) => Vector4.Transform(new Vector4(world, 1), View.ViewProjectionMatrix);

    private bool TryProject(Vector4 clip, out Vector2 screen)
    {
        if (clip.W <= 1e-4f)
        {
            screen = default;
            return false;
        }

        screen = Min + new Vector2(clip.X / clip.W * 0.5f + 0.5f, 0.5f - clip.Y / clip.W * 0.5f) * Size;
        return true;
    }
}

/// <summary>The eight corners of a box in the world, and the twelve edges between them.</summary>
public readonly struct BoxOutline
{
    /// <summary>Corner i has the box's maximum on x, y and z where bits 0, 1 and 2 of i are set.</summary>
    private static readonly (i32 From, i32 To)[] Edges =
        [(0, 1), (2, 3), (4, 5), (6, 7), (0, 2), (1, 3), (4, 6), (5, 7), (0, 4), (1, 5), (2, 6), (3, 7)];

    private readonly Vector3[] _corners;

    public BoxOutline(Vector3 min, Vector3 max, in Matrix4x4 transform)
    {
        _corners = new Vector3[8];
        for (var i = 0; i < 8; i++)
            _corners[i] = Vector3.Transform(new Vector3(
                (i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z), transform);
    }

    public ReadOnlySpan<Vector3> Corners => _corners;

    /// <summary>The edges on the screen, without what is behind the camera.</summary>
    public IEnumerable<(Vector2 From, Vector2 To)> On(ViewportProjection screen)
    {
        foreach (var (from, to) in Edges)
            if (screen.TryProject(_corners[from], _corners[to], out var a, out var b))
                yield return (a, b);
    }
}
