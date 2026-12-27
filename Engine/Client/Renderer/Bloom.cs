using Engine.Client.Renderer.Pipelines;

namespace Engine.Client.Renderer;

/// <summary>
/// Glow spilled outward by bright highlights (emissives, lamps, specular glints, sun) above <paramref name="Threshold"/>,
/// added onto the exposed scene before tone mapping.
/// </summary>
/// <param name="Strength">Scales the thresholded glow added onto the scene; 0 turns bloom off.</param>
/// <param name="Threshold">
/// Brightness in linear light above which pixels glow. 0 blurs the whole image; 1 keeps normal surfaces sharp and
/// glows only HDR highlights.
/// </param>
/// <param name="Knee">
/// Width of the soft transition around <paramref name="Threshold"/> as a share of it (0 for a hard cutoff, 0.5 for a
/// smooth ramp starting at half the threshold).
/// </param>
/// <param name="Spread">
/// From 0 to 1, how much the wide blurs count against the narrow ones; 1 leaves only the widest.
/// </param>
/// <param name="Levels">
/// How wide the widest blur is at 720p: each level doubles it. Scales automatically with viewport height so the glow
/// keeps the same screen-space radius at higher resolutions.
/// </param>
/// <param name="Damping">
/// Karis suppression for single-pixel specular fireflies; 0 preserves highlight brightness evenly, higher values dim
/// tiny bright spots.
/// </param>
public sealed record Bloom(
    bool Enabled = true,
    f32 Strength = 0.15f,
    f32 Threshold = 1f,
    f32 Knee = 0.5f,
    f32 Spread = 0.75f,
    i32 Levels = 6,
    f32 Damping = 0f)
{
    public const f32 ReferenceHeight = 720f;

    /// <summary>
    /// Effective mip level count for a viewport of <paramref name="height"/> pixels so bloom keeps the same visual
    /// radius across resolutions (fractional part smoothly blends the coarsest level).
    /// </summary>
    public f32 EffectiveLevels(u32 height) =>
        Math.Clamp(Levels + MathF.Log2(Math.Max(height, 1u) / ReferenceHeight), 1f, BlurChain.MostLevels);
}
