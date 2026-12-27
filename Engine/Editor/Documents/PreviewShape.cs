using System.Numerics;
using Engine.Client.Renderer;
using Engine.Common.Physics;

namespace Engine.Editor.Documents;

/// <summary>What a node has that isn't drawn by the renderer.</summary>
public enum PreviewShapeKind : u8
{
    Light,
    Probe,
    Zone,
    Trigger,

    /// <summary>How far another level reaches that is loaded when someone comes near.</summary>
    Level,

    /// <summary>A place without a size: a marker, a script, or a node with nothing in it.</summary>
    Place,
}

/// <summary>
/// Shows something of a document node that has no picture of its own, so it can be seen and clicked: a box, the sphere
/// a light reaches, or only a place.
/// </summary>
/// <param name="HalfExtents">Of a box; zero for a light or a place.</param>
/// <param name="Radius">How far a light reaches.</param>
/// <param name="BrightRadius">Where the light on a surface has fallen to 1, so it grows with the intensity.</param>
public readonly record struct PreviewShape(
    string Node,
    PreviewShapeKind Kind,
    RigidTransform Transform,
    Vector3 HalfExtents,
    f32 Radius,
    f32 BrightRadius,
    Vector4 Color)
{
    private const i32 CircleSegments = 48;

    /// <summary>Metres around the camera in which volumes without end are drawn.</summary>
    private const f32 Reach = 200;

    public static PreviewShape Box(string node, PreviewShapeKind kind, Vector3 position, Quaternion rotation, Vector3 size, Vector4 color) =>
        new(node, kind, new RigidTransform(position, rotation), Vector3.Abs(size) / 2, 0, 0, color);

    public static PreviewShape Light(string node, Vector3 position, Vector3 color, f32 intensity, f32 radius) =>
        new(node, PreviewShapeKind.Light, new RigidTransform(position, Quaternion.Identity), Vector3.Zero, radius,
            MathF.Min(MathF.Sqrt(MathF.Max(intensity, 0)), radius), new Vector4(Vector3.Clamp(color, new Vector3(0.15f), Vector3.One), 1));

    public static PreviewShape Place(string node, Vector3 position, Quaternion rotation) =>
        new(node, PreviewShapeKind.Place, new RigidTransform(position, rotation), Vector3.Zero, 0, 0, new Vector4(0.8f, 0.8f, 0.8f, 0.8f));

    public void AddLines(DebugLines lines, Vector3 around, bool selected)
    {
        var color = Color with { W = selected ? 1 : 0.35f };
        if (HalfExtents != Vector3.Zero) lines.AddVolume(Transform, HalfExtents, around, Reach, color);
        if (Radius <= 0) return;
        AddSphere(lines, BrightRadius, color);
        AddSphere(lines, Radius, color with { W = selected ? 0.8f : 0.12f });
    }

    private void AddSphere(DebugLines lines, f32 radius, Vector4 color)
    {
        var center = Transform.Position;
        for (var i = 0; i < CircleSegments; i++)
        {
            var (s0, c0) = MathF.SinCos(MathF.Tau * i / CircleSegments);
            var (s1, c1) = MathF.SinCos(MathF.Tau * (i + 1) / CircleSegments);
            lines.Add(center + new Vector3(c0, s0, 0) * radius, center + new Vector3(c1, s1, 0) * radius, color);
            lines.Add(center + new Vector3(c0, 0, s0) * radius, center + new Vector3(c1, 0, s1) * radius, color);
            lines.Add(center + new Vector3(0, c0, s0) * radius, center + new Vector3(0, c1, s1) * radius, color);
        }
    }
}
