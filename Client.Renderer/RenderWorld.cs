using Client.Renderer.Instancing;
using Client.Renderer.Particles;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Renderers;
using Common.Ecs;

namespace Client.Renderer;

/// <summary>
/// One self-contained renderable world (either the live server-synced world or an isolated editor shadow world).
/// Multiple <see cref="RenderWorld"/> instances share one <see cref="Resources.AssetResources"/> GPU cache and one
/// <see cref="Instanced3dDeferredRenderer"/>; switching the active world swaps all per-world state without duplicating
/// pipelines or VRAM pools.
/// </summary>
public sealed class RenderWorld(
    string name,
    bool isLive,
    NClientEcsWorld world,
    Scene scene,
    IRenderableInstanceCollectionBuilder renderBuilder,
    ICamera camera,
    ParticleSystem? particles = null,
    IReadOnlyList<IExtraDrawSource>? extraDrawSources = null,
    IReadOnlyList<IDebugLineSource>? debugLineSources = null) : IDisposable
{
    public string Name { get; set; } = name;
    public bool IsLive { get; } = isLive;
    public NClientEcsWorld World { get; } = world;
    public Scene Scene { get; } = scene;
    public IRenderableInstanceCollectionBuilder RenderBuilder { get; } = renderBuilder;
    public ICamera Camera { get; } = camera;
    public ParticleSystem Particles { get; } = particles ?? new ParticleSystem();
    public RenderableInstanceCollection DynamicInstances { get; } = new();
    public IReadOnlyList<IExtraDrawSource> ExtraDrawSources { get; } = extraDrawSources ?? [];
    public IReadOnlyList<IDebugLineSource> DebugLineSources { get; } = debugLineSources ?? [];

    public void Dispose()
    {
        Scene.UnloadLevel();
        DynamicInstances.Dispose();
        if (RenderBuilder is IDisposable disposable) disposable.Dispose();
    }
}
