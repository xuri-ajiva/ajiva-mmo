namespace Client.Renderer;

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
