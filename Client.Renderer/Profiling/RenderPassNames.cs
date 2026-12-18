namespace Client.Renderer.Profiling;

/// <summary>The span labels the renderer marks on its <see cref="GpuTimer"/>; tools group spans by them.</summary>
public static class RenderPassNames
{
    public const string GBuffer = "G-buffer";
    public const string DeferredLighting = "Deferred lighting";
    public const string LightCulling = "Light culling";
    public const string ForwardPrepass = "Forward+ prepass";
    public const string SunShadows = "Sun shadows";
    public const string IndirectLight = "Indirect light (bitmask)";
    public const string IndirectLightOff = "Indirect light (off)";
    public const string ForwardLit = "Forward+ lit (4x MSAA)";
    public const string Transparent = "Transparent (WBOIT)";
    public const string Gizmos = "Gizmos";
    public const string Compositor = "Compositor";
}
