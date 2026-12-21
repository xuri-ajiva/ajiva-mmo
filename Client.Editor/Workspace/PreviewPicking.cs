using System.Numerics;
using Client.Editor.Assets;
using Client.Editor.Documents;
using Common.Ecs;

namespace Client.Editor.Workspace;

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
    /// The box around entities: along the axes of a single one, along the world's for several. Null while nothing of
    /// them has a known size.
    /// </summary>
    public static BoxOutline? Around(NClientEcsWorld world, IReadOnlyList<EntityId> entities, PreviewAssets assets)
    {
        BoxOutline? single = null;
        var (min, max) = (new Vector3(f32.PositiveInfinity), new Vector3(f32.NegativeInfinity));
        using (world.Sync.EnterScope())
        {
            foreach (var entity in entities)
            {
                if (!world.Renderable.TryGet(entity, out var look) || assets.Bounds(look.Mesh) is not { } bounds ||
                    !world.TryGetPlacement(entity, out var at)) continue;
                var box = new BoxOutline(bounds.Min, bounds.Max, Matrix4x4.CreateScale(at.Scale) *
                    Matrix4x4.CreateFromQuaternion(at.Rotation) * Matrix4x4.CreateTranslation(at.Position));
                if (entities.Count == 1) single = box;
                foreach (var corner in box.Corners) (min, max) = (Vector3.Min(min, corner), Vector3.Max(max, corner));
            }
        }

        return single ?? (min.X <= max.X ? new BoxOutline(min, max, Matrix4x4.Identity) : null);
    }
}
