using System.Collections.Concurrent;

namespace Client.Wgsl;

/// <summary>
/// Returns the compile-time generated <see cref="IWgslShader"/> implementations without file watching or Roslyn
/// compilation, for hosts such as WebAssembly that cannot hot-reload shaders.
/// </summary>
public sealed class CompiledShaderManager : IShaderManager
{
    private readonly ConcurrentDictionary<Type, IWgslShader> _cache = new();

    public T GetCurrentShader<T>() where T : IWgslShader
        => (T)_cache.GetOrAdd(typeof(T), static type => CreateShader(type));

    private static IWgslShader CreateShader(Type type)
    {
        if (type == typeof(ICompositorShader)) return new CompositorShader();
        if (type == typeof(IDeferredShader)) return new DeferredShader();
        if (type == typeof(IGizmoShader)) return new GizmoShader();
        if (type == typeof(IImGuiShader)) return new ImGuiShader();
        if (type == typeof(IObjectSamplingShader)) return new ObjectSamplingShader();
        if (type == typeof(IPbrDeferredLightingShader)) return new PbrDeferredLightingShader();
        if (type == typeof(IPbrGBufferShader)) return new PbrGBufferShader();
        if (type == typeof(IRmlShader)) return new RmlShader();
        if (type == typeof(ITempleShader)) return new TempleShader();
        if (type == typeof(IWboitAccumShader)) return new WboitAccumShader();

        throw new NotSupportedException($"No compiled shader registered for '{type.FullName}'.");
    }
}
