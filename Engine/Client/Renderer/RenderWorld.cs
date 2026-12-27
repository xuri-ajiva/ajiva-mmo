using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Renderer.Instancing;
using Engine.Client.Renderer.Particles;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Renderers;
using Engine.Common.Core.Ecs;

namespace Engine.Client.Renderer;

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
    IReadOnlyList<IEntityDrawSource>? drawSources = null,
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

    /// <summary>The emitters that entities have, in <see cref="Particles"/>.</summary>
    public EntityEmitters Emitters => field ??= new EntityEmitters(World, Particles);
    internal RainEmitter Rain => field ??= new RainEmitter(Particles);

    /// <summary>What draws entities besides <see cref="RenderBuilder"/>.</summary>
    public IReadOnlyList<IEntityDrawSource> DrawSources { get; } = drawSources ?? [];

    /// <summary>What is drawn of the entities, by whichever source, as of the last frame.</summary>
    public EntityDraws EntityDraws { get; } = new(world);

    public IReadOnlyList<IDebugLineSource> DebugLineSources { get; } = debugLineSources ?? [];

    public void Dispose()
    {
        Scene.UnloadLevel();
        DynamicInstances.Dispose();
        if (RenderBuilder is IDisposable disposable) disposable.Dispose();
    }
}
