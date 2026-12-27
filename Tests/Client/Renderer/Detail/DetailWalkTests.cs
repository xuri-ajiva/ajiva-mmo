using System.Numerics;
using Engine.Client.Renderer.Detail;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.Shadows;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Assets;
using Xunit;

namespace Tests.Client.Renderer.Detail;

public sealed class DetailWalkTests
{
    private readonly Part _mesh = new(new DetailStep(0.1f, 1));
    private readonly Part _color = new(new DetailStep(0.01f, 1)), _normal = new(new DetailStep(0.01f, 1));

    [Fact]
    public async Task The_nearest_instance_counts_and_larger_ones_look_closer()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var draw = Draw(gpu, AlphaMode.Opaque, At(20), At(11));
        var walk = Walk(Lamp(DetailViewKind.Picture), draw);

        // The sphere has a radius of 1, and a texture repeats 4 times per metre.
        Assert.Equal(6.4f, _mesh.Sight, 2);
        Assert.Equal(1.6f, _color.Sight, 2);
        Assert.Equal(_color.Sight, _normal.Sight);

        draw.InstanceInfos[0].SetTransform(Matrix4x4.CreateScale(2) * Matrix4x4.CreateTranslation(12, 0, 0));
        walk.Look([draw], moving: false);
        Assert.Equal(12.8f, _mesh.Sight, 2);
    }

    [Theory]
    [InlineData(AlphaMode.Opaque, DetailViewKind.Shadow, true, false)]
    [InlineData(AlphaMode.Mask, DetailViewKind.Shadow, true, true)]
    [InlineData(AlphaMode.Blend, DetailViewKind.Shadow, false, false)]
    [InlineData(AlphaMode.Blend, DetailViewKind.TintedShadow, true, true)]
    public async Task Shadows_need_shapes_and_only_the_textures_that_change_the_light(AlphaMode mode, DetailViewKind kind, bool mesh,
        bool color)
    {
        await using var gpu = await TestGpu.StartAsync();
        using var draw = Draw(gpu, mode, At(11));

        Walk(Lamp(kind), draw);

        Assert.Equal((mesh, color, false), (_mesh.Sight > 0, _color.Sight > 0, _normal.Sight > 0));
    }

    [Fact]
    public async Task Shadow_maps_hear_only_of_parts_that_change_them()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var draw = Draw(gpu, AlphaMode.Mask, At(11));

        Assert.Equal(DetailChanges.None, Changes());
        _mesh.ErrorBefore = 0.15f; // 0.96 of a texel in 10 m.
        Assert.Equal(DetailChanges.None, Changes());
        _mesh.ErrorBefore = 0.17f;
        Assert.Equal(DetailChanges.Static, Changes());
        Assert.Equal(DetailChanges.Moving, Changes(moving: true));
        _mesh.ErrorBefore = 0;
        _normal.ErrorBefore = 100;
        Assert.Equal(DetailChanges.None, Changes());
        _color.ErrorBefore = 0.7f;
        Assert.Equal(DetailChanges.Static, Changes());
        draw.InstanceInfos[0].SetTransform(At(90));
        Assert.Equal(DetailChanges.None, Changes());

        DetailChanges Changes(bool moving = false)
        {
            var walk = new DetailWalk();
            var map = walk.Add(Lamp(DetailViewKind.Shadow).View, DetailViewKind.Shadow);
            walk.Look([draw], moving);
            return walk.ChangesFor(map);
        }
    }

    [Fact]
    public async Task A_picture_waits_only_for_parts_that_it_would_show()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var draw = Draw(gpu, AlphaMode.Opaque, At(11));
        Assert.False(IsWaiting(), "Nobody asked for them yet.");

        // For the camera, right in front of it.
        (_mesh.Sight, _normal.Sight) = (1000, 1000);
        new DetailPlan().Decide([_mesh, _color, _normal], ulong.MaxValue, ulong.MaxValue, []);
        Assert.False(IsWaiting(), "0.64 and 0.016 of a texel at this distance.");

        draw.InstanceInfos[0].SetTransform(At(5));
        Assert.True(IsWaiting());
        _mesh.Complete();
        Assert.False(IsWaiting());

        bool IsWaiting()
        {
            var walk = new DetailWalk();
            var probe = walk.Add(Lamp(DetailViewKind.Picture).View, DetailViewKind.Picture);
            walk.Look([draw], moving: false);
            return walk.IsWaiting(probe);
        }
    }

    [Fact]
    public async Task A_walk_can_take_several_frames()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var near = Draw(gpu, AlphaMode.Opaque, At(11));
        using var far = Draw(gpu, AlphaMode.Opaque, At(20));
        var draws = Enumerable.Repeat(far, 39).Append(near).ToArray();
        var walk = Walk(Lamp(DetailViewKind.Picture), far);
        var seen = _mesh.Sight;

        Assert.False(walk.LookOn(draws, [], TimeSpan.Zero));
        Assert.False(walk.LookOn(draws, [], TimeSpan.Zero));
        Assert.Equal(seen, _mesh.Sight);
        Assert.True(walk.LookOn(draws, [], TimeSpan.Zero));
        Assert.True(_mesh.Sight > seen);

        walk.Clear();
        Assert.False(walk.LookOn(draws, [], TimeSpan.Zero));
        Assert.True(walk.LookOn(draws, [], TimeSpan.MaxValue));
    }

    [Fact]
    public async Task Moving_draws_take_several_frames_too_and_may_come_and_go()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var crowd = Draw(gpu, AlphaMode.Opaque, [.. Enumerable.Repeat(At(20), 200), At(11)]);
        using var other = Draw(gpu, AlphaMode.Opaque, At(20));
        var walk = Walk(Lamp(DetailViewKind.Picture), other);
        var seen = _mesh.Sight;

        Assert.False(walk.LookOn([], [crowd], TimeSpan.Zero));
        Assert.Equal(seen, _mesh.Sight);
        Assert.False(walk.LookOn([], [crowd], TimeSpan.Zero));
        Assert.True(_mesh.Sight > seen, "The last one is near.");
        Assert.True(walk.LookOn([], [crowd], TimeSpan.Zero));

        Assert.False(walk.LookOn([], [other, crowd], TimeSpan.Zero), "One more has come.");
        Assert.True(walk.LookOn([], [crowd], TimeSpan.Zero));
    }

    [Fact]
    public async Task Materials_say_what_is_missing_and_shadows_dont_care()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var draw = Draw(gpu, AlphaMode.Mask, At(5));
        draw.WorldBounds = (new Vector3(4), new Vector3(6));
        draw.Write();
        PbrInstancedMeshBuffer[] draws = [draw];
        var statics = new StaticDraws(shaded: true);
        statics.Update(draws, true, out _);

        Assert.Equal(LoadedDetail.Complete, Marked());
        _normal.Sight = 1000;
        new DetailPlan().Decide([_mesh, _color, _normal], 0, 0, []);
        Assert.Equal(LoadedDetail.Complete + 1, Marked());
        Assert.True(statics.Update(draws, true, out var changed));
        Assert.Equal(0, changed.Length);

        uint Marked()
        {
            new DetailWalk().Mark([draw]);
            Assert.Equal(PbrMaterials.BaseColorBit | PbrMaterials.NormalBit, draw.Material.TextureFlags & ~LoadedDetail.Mask);
            return (draw.Material.TextureFlags & LoadedDetail.Mask) >> LoadedDetail.Shift;
        }
    }

    [Fact]
    public async Task Static_draws_report_where_they_changed_but_not_that_they_got_finer()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var draw = Draw(gpu, AlphaMode.Mask, At(5));
        using var other = Draw(gpu, AlphaMode.Blend, At(9));
        (draw.WorldBounds, other.WorldBounds) = ((new Vector3(4), new Vector3(6)), (new Vector3(8), new Vector3(10)));
        PbrInstancedMeshBuffer[] draws = [draw, other];
        var statics = new StaticDraws(shaded: false);

        Assert.False(statics.Update(draws, true, out _));
        Assert.True(statics.Update(draws, true, out var changed));
        Assert.Equal(0, changed.Length);

        var (vertices, indices) = MeshletBuilderTests.Sphere(10);
        draw.Mesh.Data.Replace(gpu.Loader.SceneBuffers.Upload(vertices, MeshletBuilder.Build(vertices, indices)));
        Assert.True(statics.Update(draws, true, out changed));
        Assert.Equal(0, changed.Length);

        draw.WorldBounds = (new Vector3(5), new Vector3(7));
        other.Material.BaseColorFactorRef = new Vector4(1, 0, 0, 0.5f);
        Assert.True(statics.Update(draws, true, out changed));
        Assert.Equal([(4f, false), (5f, false), (8f, true), (8f, true)], changed.ToArray().Select(c => (c.Min.X, c.Glass)));

        draw.WorldBounds = null;
        Assert.False(statics.Update(draws, true, out _));
        Assert.False(statics.Update([draw], true, out _));
    }

    /// <summary>64 texels per metre at a distance of a metre.</summary>
    private static (DetailView View, DetailViewKind Kind) Lamp(DetailViewKind kind) =>
        (DetailView.Cube(Vector3.Zero, 50, 128, 1), kind);

    private static DetailWalk Walk((DetailView View, DetailViewKind Kind) view, PbrInstancedMeshBuffer draw)
    {
        var walk = new DetailWalk();
        walk.Add(view.View, view.Kind);
        walk.Look([draw], moving: false);
        return walk;
    }

    private static Matrix4x4 At(float x) => Matrix4x4.CreateTranslation(x, 0, 0);

    private PbrInstancedMeshBuffer Draw(TestGpu gpu, AlphaMode mode, params Matrix4x4[] transforms)
    {
        var (vertices, indices) = MeshletBuilderTests.Sphere(16);
        var mesh = gpu.Loader.CreatePbrMesh("sphere", vertices, MeshletBuilder.Build(vertices, indices), textureDensity: new Vector2(4));
        mesh.Data.Detail = _mesh;
        var material = new PbrMaterial
        {
            AlphaMode = (uint)mode, TextureFlags = PbrMaterials.BaseColorBit | PbrMaterials.NormalBit,
        };
        var draw = new PbrInstancedMeshBuffer(mesh, material, transforms.Select(transform =>
        {
            var instance = new SceneInstance();
            instance.SetTransform(transform);
            return instance;
        }))
        {
            BaseColorTexture = gpu.Loader.DefaultTexture.Clone("color"), NormalTexture = gpu.Loader.DefaultTexture.Clone("normal"),
        };
        draw.BaseColorTexture.Data.Detail = _color;
        draw.NormalTexture.Data.Detail = _normal;
        return draw;
    }

    private sealed class Part(DetailStep step) : StreamedAsset(new AssetEntry(default, AssetType.Mesh, "", [], []), 0, step)
    {
        protected internal override bool IsGone => false;
        protected internal override IDisposable Keep() => throw new NotSupportedException();
        protected internal override Task<Action> PrepareAsync(int target) => throw new NotSupportedException();
    }
}
