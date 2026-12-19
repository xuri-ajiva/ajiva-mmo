namespace Client.Renderer;

/// <summary>
/// Light that bright things spill over their surroundings, as in a lens. Everything spills the same share, so there is no
/// threshold from which on something glows.
/// </summary>
/// <param name="Strength">How much of the picture is replaced by its blurred copy; 1 shows only that.</param>
/// <param name="Spread">
/// From 0 to 1, how much the wide blurs count against the narrow ones; 1 leaves only the widest.
/// </param>
/// <param name="Levels">How wide the widest blur is, in pixels: each level doubles it. At most 8.</param>
/// <param name="Damping">
/// How much less a bright pixel counts than its neighbours. Keeps tiny bright spots from flickering, but dims their glow;
/// 0 counts all pixels alike.
/// </param>
public sealed record Bloom(bool Enabled = true, f32 Strength = 0.04f, f32 Spread = 0.75f, i32 Levels = 6, f32 Damping = 1f);
