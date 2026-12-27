using System.Numerics;
using Engine.Editor.Documents;
using Engine.Editor.Workspace;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;
using Xunit;

namespace Tests.Editor;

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
        var draws = kit.World.EntityDraws;
        var (a, b, undrawn) = (world.CreateEntity(), world.CreateEntity(), world.CreateEntity());
        draws.Add(kit.Draw(new Vector3(1), Matrix4x4.Identity), [a]);
        draws.Add(kit.Draw(new Vector3(1), Matrix4x4.CreateScale(2) * Matrix4x4.CreateTranslation(10, 0, 0)), b);

        var one = PreviewPicking.Around(draws, new HashSet<EntityId> { b })!.Value;
        Assert.Equal(new Vector3(8, -2, -2), one.Corners[0]);
        var both = PreviewPicking.Around(draws, new HashSet<EntityId> { a, b })!.Value;
        Assert.Equal((new Vector3(-1, -2, -2), new Vector3(12, 2, 2)), (both.Corners[0], both.Corners[7]));
        Assert.Null(PreviewPicking.Around(draws, new HashSet<EntityId> { undrawn }));
    }

    [Fact]
    public void An_entity_that_is_not_drawn_has_a_marker_to_click()
    {
        using var kit = new PreviewKit();
        var world = kit.World.World;
        var (drawn, lamp) = (world.CreateEntity(), world.CreateEntity());
        world.Position.Set(drawn, new Position(new Vector3(0, 0, -5)));
        world.Position.Set(lamp, new Position(new Vector3(0, 0, -10)));
        kit.World.EntityDraws.Add(kit.Draw(new Vector3(1), Matrix4x4.Identity), drawn);

        var markers = new EntityMarkers();
        markers.Refresh(kit.World);
        Assert.Equal(lamp, markers.At(kit.World, Screen, new Vector2(600, 550)));
        Assert.Equal(EntityId.Invalid, markers.At(kit.World, Screen, new Vector2(640, 550)));
    }
}
