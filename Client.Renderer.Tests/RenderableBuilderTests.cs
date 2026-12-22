using System.Numerics;
using Client.Renderer.Instancing;
using Client.Renderer.Resources;
using Client.WebGpu;
using Common.Assets;
using Common.Ecs;
using Common.SpacialPartitioning;
using Common.Systems;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Client.Renderer.Tests;

/// <summary>Entities come and go in bursts when they cross chunks; drawing must keep up without starting over.</summary>
public sealed class RenderableBuilderTests : IAsyncLifetime
{
    private IHost _host = null!;
    private GpuContextHost _gpu = null!;
    private readonly NClientEcsWorld _world = new();
    private readonly RenderableInstanceCollection _target = new();
    private UnifiedRenderableInstanceCollectionBuilder _builder = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddLogging();
        builder.Services.AddMetrics();
        builder.Services.AddWebGpu(builder.Configuration, DawnFeatures.ForMultiThreadedDevice);
        builder.Services.AddSingleton<ResourceManager>();
        _host = builder.Build();
        _gpu = _host.Services.GetRequiredService<GpuContextHost>();
        var loader = _host.Services.GetRequiredService<ResourceManager>();
        try
        {
            await _gpu.StartingAsync(TestContext.Current.CancellationToken);
            await loader.StartingAsync(TestContext.Current.CancellationToken);
        }
        catch (GpuUnavailableException exception)
        {
            Assert.Skip($"No compatible Dawn adapter: {exception.Message}");
        }

        _world.InitGrid(new SpacialGridInfo(new ChunkCoord(32, 32, 32, 1)));
        var scene = new Scene(loader, _host.Services.GetRequiredService<GpuUploadQueue>());
        _builder = new UnifiedRenderableInstanceCollectionBuilder(_world, loader, scene);
    }

    public async ValueTask DisposeAsync()
    {
        _target.Dispose();
        _builder?.Dispose();
        _host.Services.GetRequiredService<GpuRetireQueue>().Flush();
        await _gpu.StoppedAsync(CancellationToken.None);
        _host.Dispose();
    }

    [Fact]
    public void A_draw_stays_while_entities_of_its_look_come_and_go()
    {
        var first = Spawn(Vector3.Zero);
        Frame();
        var draw = Assert.Single(_target.Meshes);

        var second = Spawn(Vector3.One);
        Frame();
        Assert.Same(draw, Assert.Single(_target.Meshes));
        Assert.Equal(2, draw.InstanceInfos.Length);

        _world.DeleteEntity(first);
        _world.DeleteEntity(second);
        Frame();
        Assert.Empty(_target.Meshes);
    }

    [Fact]
    public void Entities_that_cast_no_shadow_get_a_draw_of_their_own()
    {
        Spawn(Vector3.Zero);
        var lamp = Spawn(Vector3.One);
        _world.Renderable.Set(lamp, new Renderable { Shadows = ShadowCasting.Off });
        Frame();
        Assert.Equal([false, true], _target.Meshes.Select(draw => draw.CastsShadows).Order());

        _world.Renderable.Set(lamp, new Renderable());
        Frame();
        Assert.True(Assert.Single(_target.Meshes).CastsShadows);
    }

    /// <summary>When an entity before it goes, an entity moves to another instance but must go on from where it was drawn.</summary>
    [Fact]
    public void Smoothing_follows_the_entity_not_its_instance()
    {
        var before = Spawn(new Vector3(0, 0, 0));
        var entity = Spawn(new Vector3(10, 0, 0));
        for (var i = 0; i < 100; i++) Frame();

        _world.DeleteEntity(before);
        _world.Position.Set(entity, new Position(new Vector3(12, 0, 0)));
        Frame(0.01f);

        // Part of the way from 10 to 12: not from where the other entity was, and not snapped to the end.
        var x = Assert.Single(_target.Meshes).InstanceInfos[0].GetTransform().Translation.X;
        Assert.InRange(x, 10.1f, 11.9f);
    }

    [Fact]
    public async Task Drawing_while_another_thread_changes_the_world_under_its_lock()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var changes = Task.Run(() =>
        {
            var random = new Random(4);
            var alive = new List<EntityId>();
            while (!stop.IsCancellationRequested)
            {
                using var sync = _world.Sync.EnterScope();
                for (var i = 0; i < 50; i++)
                {
                    if (alive.Count > 0 && random.Next(2) == 0)
                    {
                        var at = random.Next(alive.Count);
                        _world.DeleteEntity(alive[at]);
                        alive.RemoveAt(at);
                    }
                    else
                    {
                        alive.Add(Spawn(new Vector3(random.NextSingle() * 100, 0, 0)));
                    }
                }
            }
        }, TestContext.Current.CancellationToken);

        while (!stop.IsCancellationRequested) Frame();
        await changes;
    }

    [Fact]
    public void Unused_entity_appearances_are_released_after_grace_period()
    {
        var loader = _host.Services.GetRequiredService<ResourceManager>();
        var scene = new Scene(loader, _host.Services.GetRequiredService<GpuUploadQueue>());
        using var appearances = new EntityAppearances(loader, scene, TimeSpan.FromSeconds(10));
        var key = (default(AssetId), default(AssetId));

        using (var draw = appearances.CreateDraw(key))
        {
            Assert.Equal(1, appearances.CachedCount);
        }

        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        appearances.UpdateActive(new HashSet<(AssetId, AssetId)>(), t0);
        Assert.Equal(0, appearances.TrimUnused(t0 + System.Diagnostics.Stopwatch.Frequency * 5));
        Assert.Equal(1, appearances.CachedCount);

        Assert.Equal(1, appearances.TrimUnused(t0 + System.Diagnostics.Stopwatch.Frequency * 11));
        Assert.Equal(0, appearances.CachedCount);
    }

    private EntityId Spawn(Vector3 position)
    {
        var entity = _world.CreateEntity();
        _world.Position.Set(entity, new Position(position));
        _world.Renderable.Set(entity, new Renderable());
        return entity;
    }

    private void Frame(float seconds = 0.016f)
    {
        _builder.PrepareDrawEntities(_target);
        _builder.UpdateDrawEntities(new UpdateInfo(1, seconds, 1), _target);
    }
}
