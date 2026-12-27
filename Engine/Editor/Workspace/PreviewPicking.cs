using System.Numerics;
using Engine.Editor.Documents;
using Engine.Client.Renderer.Instancing;
using Engine.Common.Core.Ecs;

namespace Engine.Editor.Workspace;

/// <summary>Finds what a click hits that the renderer doesn't draw, and how big a selection is.</summary>
public static class PreviewPicking
{
    /// <summary>Pixels around a shape's middle, and around the edges of its box, in which a click hits it.</summary>
    private const f32 MiddleReach = 10, EdgeReach = 5;

    /// <summary>The shape at <paramref name="mouse"/> that is closest to the camera, or null.</summary>
    public static PreviewShape? ShapeAt(IReadOnlyList<PreviewShape> shapes, ViewportProjection screen, Vector2 mouse)
    {
        PreviewShape? closest = null;
        var closestDistance = f32.PositiveInfinity;
        foreach (var shape in shapes)
        {
            var distance = Vector3.Distance(shape.Transform.Position, screen.View.Position);
            if (distance >= closestDistance || !Hits(shape, screen, mouse)) continue;
            (closest, closestDistance) = (shape, distance);
        }

        return closest;
    }

    private static bool Hits(in PreviewShape shape, ViewportProjection screen, Vector2 mouse)
    {
        if (screen.TryProject(shape.Transform.Position, out var middle) && Vector2.Distance(middle, mouse) <= MiddleReach) return true;
        if (shape.HalfExtents == Vector3.Zero) return false;
        var transform = Matrix4x4.CreateFromQuaternion(shape.Transform.Rotation) * Matrix4x4.CreateTranslation(shape.Transform.Position);
        foreach (var (from, to) in new BoxOutline(-shape.HalfExtents, shape.HalfExtents, transform).On(screen))
            if (ViewportProjection.DistanceToSegment(mouse, from, to) <= EdgeReach)
                return true;
        return false;
    }

    /// <summary>
    /// The box around what is drawn of some entities: along the axes of a single one, along the world's for several. Null
    /// if nothing is.
    /// </summary>
    public static BoxOutline? Around(EntityDraws draws, IReadOnlySet<EntityId> entities)
    {
        var boxes = draws.BoxesOf(entities);
        if (boxes is [var (from, to, transform)]) return new BoxOutline(from, to, transform);
        if (boxes.Count == 0) return null;
        var (min, max) = (new Vector3(f32.PositiveInfinity), new Vector3(f32.NegativeInfinity));
        foreach (var box in boxes)
            foreach (var corner in new BoxOutline(box.Min, box.Max, box.Transform).Corners)
                (min, max) = (Vector3.Min(min, corner), Vector3.Max(max, corner));
        return new BoxOutline(min, max, Matrix4x4.Identity);
    }
}
