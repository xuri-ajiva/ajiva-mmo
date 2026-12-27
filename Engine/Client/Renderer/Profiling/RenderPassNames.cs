namespace Engine.Client.Renderer.Profiling;

/// <summary>The labels the renderer times its passes under on its <see cref="GpuTimer"/>; tools group times by them.</summary>
public static class RenderPassNames
{
    public const string Sky = "Sky";
    public const string Skinning = "Skinning";
    public const string Probes = "Reflection probes";
    public const string GeometryCulling = "Geometry culling";
    public const string DepthPyramid = "Depth pyramid";
    public const string GBuffer = "G-buffer";
    public const string DeferredLighting = "Deferred lighting";
    public const string LightCulling = "Light culling";
    public const string ForwardPrepass = "Forward+ prepass";
    public const string SunShadows = "Sun shadows";
    public const string LightShadows = "Light shadows";
    public const string IndirectLight = "Indirect light (bitmask)";
    public const string IndirectLightOff = "Indirect light (off)";
    public const string Reflections = "Reflections";
    public const string ForwardLit = "Forward+ lit (4x MSAA)";
    public const string Visibility = "Visibility buffer (4x MSAA)";
    public const string VisibilityResolve = "Visibility resolve";
    public const string SurfaceSorting = "Surface sorting";
    public const string MaterialShading = "Material shading";
    public const string IndirectComposite = "Indirect composite";
    public const string Transparent = "Transparent (WBOIT)";
    public const string ParticlesSimulate = "Particles (simulate)";
    public const string ParticlesDraw = "Particles (draw)";
    public const string Gizmos = "Gizmos";
    public const string Fog = "Fog";
    public const string SceneMerge = "Scene merge";
    public const string Exposure = "Auto exposure";
    public const string DepthOfField = "Depth of field";
    public const string Bloom = "Bloom";
    public const string Compositor = "Compositor";
}
