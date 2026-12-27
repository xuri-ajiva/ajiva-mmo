using System.Numerics;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Shadows;
using Engine.Client.Renderer.Wgsl;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class CasterMotionTests
{
    [Fact]
    public async Task Reports_where_instances_came_to_and_where_they_left()
    {
        await using var gpu = await TestGpu.StartAsync();
        var (vertices, indices) = MeshletBuilderTests.Sphere(8);
        using var draw = MeshletPipelineTests.Draw(gpu.Loader, vertices, indices, false, new Vector3(1, 0, 0), new Vector3(5, 0, 0));
        var motion = new CasterMotion();

        Assert.Equal([1f, 5f], Moved(motion, draw));
        Assert.Empty(Moved(motion, draw));

        Place(draw, 1, new Vector3(7, 0, 0));
        Assert.Equal([5f, 7f], Moved(motion, draw));

        draw._instanceInfos.RemoveAt(1);
        Assert.Equal([7f], Moved(motion, draw));
        Assert.Equal([1f], Moved(motion));
        Assert.Empty(Moved(motion));
    }

    [Fact]
    public async Task Draws_that_count_their_changes_are_compared_only_after_one()
    {
        await using var gpu = await TestGpu.StartAsync();
        var (vertices, indices) = MeshletBuilderTests.Sphere(8);
        using var draw = MeshletPipelineTests.Draw(gpu.Loader, vertices, indices, false, new Vector3(1, 0, 0));
        var motion = new CasterMotion();
        draw.CountInstancesChange();
        Moved(motion, draw);

        Place(draw, 0, new Vector3(3, 0, 0));
        Assert.Empty(Moved(motion, draw));
        draw.CountInstancesChange();
        Assert.Equal([1f, 3f], Moved(motion, draw));
    }

    [Fact]
    public async Task Steps_too_small_to_see_count_once_they_add_up()
    {
        await using var gpu = await TestGpu.StartAsync();
        var (vertices, indices) = MeshletBuilderTests.Sphere(8);
        using var draw = MeshletPipelineTests.Draw(gpu.Loader, vertices, indices, false, Vector3.Zero);
        var motion = new CasterMotion();
        Moved(motion, draw);

        var reported = 0;
        for (var step = 1; step <= 100; step++)
        {
            Place(draw, 0, new Vector3(step * 0.0005f, 0, 0));
            if (Moved(motion, draw).Length > 0) reported++;
        }

        Assert.InRange(reported, 15, 30);
    }

    private static void Place(PbrInstancedMeshBuffer draw, int instance, Vector3 position)
    {
        ref SceneInstance placed = ref draw.InstanceInfos[instance];
        placed.SetTransform(Matrix4x4.CreateTranslation(position));
    }

    /// <summary>The x of every place reported.</summary>
    private static float[] Moved(CasterMotion motion, params PbrInstancedMeshBuffer[] draws) =>
        [.. motion.Update(draws).ToArray().Select(sphere => MathF.Round(sphere.X, 2))];
}
