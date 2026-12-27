using Engine.Client.Renderer.Culling;
using Engine.Client.Renderer.Resources;
using WebGpuSharp;

namespace Engine.Client.Renderer.Pipelines;

/// <summary>
/// Compiles pipelines on other threads. Large shaders take seconds the first time, so they compile side by side while
/// the rest starts, and only who draws with one waits for it. The browser has one thread and compiles at once.
/// </summary>
internal static class BackgroundPipelines
{
    /// <param name="layout">Disposed when it is done, like <paramref name="module"/>.</param>
    public static Task<T> Create<T>(PipelineLayout layout, ShaderModule module, Func<T> create)
    {
        return OperatingSystem.IsBrowser() ? Task.FromResult(Compile()) : Task.Run(Compile);

        T Compile()
        {
            using (layout)
            using (module)
                return create();
        }
    }

    /// <summary>Runs all of <paramref name="work"/>, side by side where there are threads, and returns when it is done.</summary>
    public static void RunTogether(List<Action> work)
    {
        if (OperatingSystem.IsBrowser() || work.Count == 1)
            foreach (var part in work) part();
        else
            Parallel.ForEach(work, part => part());
    }

    /// <summary>The pipeline, once it is there.</summary>
    public static T Get<T>(this Task<T> pipeline) => pipeline.GetAwaiter().GetResult();
}

/// <summary>A pipeline that leaves out back faces and one for double-sided materials, compiled in the background.</summary>
internal sealed class SidedPipelines
{
    private readonly Task<(RenderPipeline Front, RenderPipeline Both)> _pipelines;

    /// <inheritdoc cref="BackgroundPipelines.Create"/>
    public SidedPipelines(PipelineLayout layout, ShaderModule module, string label,
        Func<string, CullMode, RenderPipeline> create)
    {
        _pipelines = BackgroundPipelines.Create(layout, module,
            () => (create(label, CullMode.Back), create($"{label}_DoubleSided", CullMode.None)));
        For = bucket => bucket.DoubleSided ? _pipelines.Get().Both : _pipelines.Get().Front;
    }

    public Func<MeshletBucket, RenderPipeline> For { get; }

    public void Retire(ResourceManager loader)
    {
        loader.Retire(_pipelines.Get().Front);
        loader.Retire(_pipelines.Get().Both);
    }
}
