namespace Client.Renderer;

/// <summary>How opaque meshes are lit. Both exist only while Forward+ replaces deferred (docs/rendering-plan.md).</summary>
public enum RenderPath
{
    /// <summary>G-buffer pass, then a fullscreen pass that loops over every light.</summary>
    Deferred,

    /// <summary>Lights sorted into view clusters in compute, then one pass that shades each mesh directly.</summary>
    ForwardPlus,
}
