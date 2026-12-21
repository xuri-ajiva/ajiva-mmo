using System.Numerics;
using Client.Editor.Documents;
using Client.Editor.Workspace;
using Client.Renderer.PbrRenderer;
using Common.Assets;
using Common.Ecs;
using Common.SpacialPartitioning;
using Xunit;

namespace Client.Editor.Tests;

public sealed class PreviewPickingTests
{
    /// <summary>At the origin, looking along -Z, 90 degrees high and wide, on a picture of 1000 pixels at (100, 50).</summary>
    private static readonly ViewportProjection Screen = new(
        new CameraView(Vector3.Zero, Matrix4x4.Identity,
            Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 2, 1, 0.1f, 100)),
        new Vector2(100, 50), new Vector2(1000));

    private static PreviewShape Box(string node, Vector3 position, f32 size) =>
        PreviewShape.Box(node, PreviewShapeKind.Zone, position, Quaternion.Identity, new Vector3(size), Vector4.One);

    [Fact]
    public void Points_and_rays_agree()
    {
        Assert.True(Screen.TryProject(new Vector3(0, 0, -5), out var middle));
        Assert.Equal(new Vector2(600, 550), middle);
        Assert.True(Screen.TryProject(new Vector3(2, 1, -4), out var side));
        Assert.True(Vector3.Distance(Vector3.Normalize(new Vector3(2, 1, -4)), Screen.RayThrough(side)) < 1e-4f);
        Assert.False(Screen.TryProject(new Vector3(0, 0, 5), out _));
    }

    [Fact]
    public void A_line_that_passes_the_camera_is_cut_off_and_keeps_its_direction()
    {
        Assert.True(Screen.TryProject(new Vector3(1, 0, -10), new Vector3(1, 0, 10), out var far, out var near));
        Assert.Equal(550, far.Y, 0.01f);
        Assert.Equal(650, far.X, 0.01f);
        Assert.True(near.X > 1100, $"Ends at {near}, inside the picture.");
        Assert.False(Screen.TryProject(new Vector3(1, 0, 1), new Vector3(1, 0, 10), out _, out _));
    }

    [Fact]
    public void Boxes_are_hit_at_their_middle_and_edges_but_not_between()
    {
        PreviewShape[] shapes = [Box("room", new Vector3(0, 0, -10), 10)];
        Assert.Equal("room", PreviewPicking.ShapeAt(shapes, Screen, new Vector2(605, 550))?.Node);
        // The near face is 5 m away and reaches 5 m to the side, so its edge is the picture's.
        Assert.Equal("room", PreviewPicking.ShapeAt(shapes, Screen, new Vector2(1098, 400))?.Node);
        Assert.Null(PreviewPicking.ShapeAt(shapes, Screen, new Vector2(700, 700 - 60)));
    }

    [Fact]
    public void The_closer_of_two_shapes_is_hit()
    {
        PreviewShape[] shapes =
        [
            Box("far", new Vector3(0, 0, -20), 1),
            PreviewShape.Light("lamp", new Vector3(0, 0, -6), Vector3.One, 5, 5),
            Box("behind", new Vector3(0, 0, 3), 1),
        ];
        Assert.Equal("lamp", PreviewPicking.ShapeAt(shapes, Screen, new Vector2(600, 550))?.Node);
    }

    [Fact]
    public void A_selection_box_goes_around_every_entity()
    {
        using var kit = new PreviewKit();
        var world = kit.World.World;
        world.InitGrid(new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1)));
        var (a, b) = (Cube(new Vector3(0), 1), Cube(new Vector3(10, 0, 0), 2));

        var one = PreviewPicking.Around(world, [b], kit.Assets)!.Value;
        Assert.Equal(new Vector3(8, -2, -2), one.Corners[0]);
        var both = PreviewPicking.Around(world, [a, b], kit.Assets)!.Value;
        Assert.Equal((new Vector3(-1, -2, -2), new Vector3(12, 2, 2)), (both.Corners[0], both.Corners[7]));
        Assert.Null(PreviewPicking.Around(world, [world.CreateEntity()], kit.Assets));

        EntityId Cube(Vector3 position, f32 scale)
        {
            var entity = world.CreateEntity();
            world.Position.Set(entity, new Position(position));
            world.Rotation.Set(entity, new Rotation(Quaternion.Identity));
            world.Scale.Set(entity, new Scale { Value = new Vector3(scale) });
            world.Renderable.Set(entity, new Renderable { Mesh = default });
            return entity;
        }
    }
}
