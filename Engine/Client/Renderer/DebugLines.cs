using System.Numerics;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Physics;
using GlmSharp;
using Engine.Interception;

namespace Engine.Client.Renderer;

/// <summary>Something that can be looked at as lines in the scene, such as colliders. Asked every frame on the render thread.</summary>
[ExcludeFromInterception]
public interface IDebugLineSource
{
    void AddLines(DebugLines lines, in CameraViews camera);
}

/// <summary>One frame's lines, in world space.</summary>
public sealed class DebugLines
{
    /// <summary>More are left out, and <see cref="LeftOut"/> counts them.</summary>
    public const i32 MaxLines = 150_000;

    internal readonly List<LineVertex> Vertices = [];

    public i32 Count => Vertices.Count / 2;
    public i32 LeftOut { get; private set; }

    /// <summary>What <see cref="ShapeOutline"/> fills, between frames only.</summary>
    private readonly List<(Vector3 From, Vector3 To)> _outline = [];

    public void Clear()
    {
        Vertices.Clear();
        LeftOut = 0;
    }

    public void Add(Vector3 from, Vector3 to, Vector4 color)
    {
        if (Count >= MaxLines)
        {
            LeftOut++;
            return;
        }

        var c = new vec4(color.X, color.Y, color.Z, color.W);
        Vertices.Add(new LineVertex { Position = new vec3(from.X, from.Y, from.Z), Color = c });
        Vertices.Add(new LineVertex { Position = new vec3(to.X, to.Y, to.Z), Color = c });
    }

    /// <param name="near">Of a mesh, only the triangles in this box.</param>
    public void Add(Shape shape, in RigidTransform transform, in Aabb near, Vector4 color)
    {
        _outline.Clear();
        ShapeOutline.Add(shape, transform, near, _outline);
        foreach (var (from, to) in _outline) Add(from, to, color);
    }

    /// <summary>A box, or the part of a huge one within <paramref name="reach"/> of <paramref name="around"/>, with crossed faces.</summary>
    public void AddVolume(in RigidTransform transform, Vector3 halfExtents, Vector3 around, f32 reach, Vector4 color)
    {
        var middle = transform.ApplyInverse(around);
        var min = Vector3.Max(-halfExtents, Vector3.Min(middle - new Vector3(reach), halfExtents));
        var max = Vector3.Min(halfExtents, Vector3.Max(middle + new Vector3(reach), -halfExtents));
        var frame = transform;
        for (var axis = 0; axis < 3; axis++)
        {
            var (u, v) = ((axis + 1) % 3, (axis + 2) % 3);
            for (var side = 0; side < 4; side++)
            {
                var from = min;
                from[u] = (side & 1) == 0 ? min[u] : max[u];
                from[v] = (side & 2) == 0 ? min[v] : max[v];
                var to = from;
                to[axis] = max[axis];
                Line(from, to);
            }

            for (var side = 0; side < 2; side++)
            {
                var from = side == 0 ? min : max;
                var to = from;
                (from[u], from[v]) = (min[u], min[v]);
                (to[u], to[v]) = (max[u], max[v]);
                Line(from, to);
                (from[u], to[u]) = (to[u], from[u]);
                Line(from, to);
            }
        }

        void Line(Vector3 from, Vector3 to) => Add(frame.Apply(from), frame.Apply(to), color);
    }

    /// <summary>What a camera sees, up to <paramref name="depth"/> away.</summary>
    public void AddFrustum(in CameraView view, f32 depth, Vector4 color)
    {
        var (forward, right, up) = view.Rays;
        Span<Vector3> corners = [forward - right - up, forward + right - up, forward + right + up, forward - right + up];
        for (var i = 0; i < 4; i++)
        {
            Add(view.Position, view.Position + corners[i] * depth, color);
            foreach (var at in (ReadOnlySpan<f32>)[1, depth])
                Add(view.Position + corners[i] * at, view.Position + corners[(i + 1) % 4] * at, color);
        }
    }
}
