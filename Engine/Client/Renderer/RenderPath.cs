namespace Engine.Client.Renderer;

/// <summary>How opaque meshes are lit. They exist side by side to be compared.</summary>
public enum RenderPath
{
    /// <summary>G-buffer pass, then a fullscreen pass that loops over every light.</summary>
    Deferred,

    /// <summary>Lights sorted into view clusters in compute, then one pass that shades each mesh directly.</summary>
    ForwardPlus,

    /// <summary>
    /// One multisampled pass that writes only which triangle is visible, then shading per material of just those
    /// pixels, with Forward+'s light clusters.
    /// </summary>
    VisibilityBuffer,
}

/// <summary>How finely <see cref="RenderPath.VisibilityBuffer"/> looks at what covers a pixel.</summary>
public enum EdgeSampling
{
    /// <summary>16 samples while hair is in view, 4 otherwise.</summary>
    Automatic,

    /// <summary>4 samples per pixel.</summary>
    Normal,

    /// <summary>16 samples per pixel. Needs four times the memory for ids and depth: 265 MB at 1920x1080.</summary>
    Fine,
}
