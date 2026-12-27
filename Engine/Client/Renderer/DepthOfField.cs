namespace Engine.Client.Renderer;

/// <summary>How <see cref="DepthOfField"/> blurs.</summary>
public enum DefocusBlur : u8
{
    /// <summary>A plain soft blur, like fog on the glass: cheap, and small lamps fade away.</summary>
    Soft,

    /// <summary>Every point spreads over an evenly bright disc, as in a lens.</summary>
    Discs,

    /// <summary>
    /// <see cref="Discs"/>, and small bright things such as distant lamps get a disc of their own each, with a sharp edge.
    /// </summary>
    Bokeh,
}

/// <summary>
/// Only what is as far away as the focus is sharp, like in a photo taken with a fast lens. Before and behind it, points
/// become discs.
/// </summary>
/// <param name="Aperture">
/// How wide the disc of a point far away is as a share of the picture's height, times the focus distance in metres: 0.14
/// makes it 5.6 % when focusing at 2.5 m. The further away the focus, the less there is out of focus, as in a real lens.
/// </param>
/// <param name="FocusDistance">In metres along the view; 0 focuses on whatever is in the middle of the picture.</param>
/// <param name="FocusSeconds">About how long finding a new focus takes; 0 for at once.</param>
/// <param name="MostBlur">The widest that discs get, as a share of the picture's height. Wide ones take longer to draw.</param>
public sealed record DepthOfField(
    bool Enabled = false,
    f32 Aperture = 0.14f,
    f32 FocusDistance = 0f,
    f32 FocusSeconds = 0.25f,
    f32 MostBlur = 0.07f,
    DefocusBlur Blur = DefocusBlur.Bokeh)
{
    /// <summary>
    /// The disc of a point as a share of the picture's height, positive behind the focus and negative before it. The same
    /// as <c>DefocusCommon.DiscRadius</c> on the GPU calculates in pixels.
    /// </summary>
    public f32 DiscOf(f32 distance, f32 focus) =>
        Math.Clamp(Aperture * (1 / focus - 1 / distance), -MostBlur, MostBlur);
}
