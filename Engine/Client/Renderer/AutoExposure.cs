namespace Engine.Client.Renderer;

/// <summary>
/// Adjusts <see cref="ColorGrading.Exposure"/> to how bright the picture is, as an eye gets used to light and dark.
/// </summary>
/// <param name="Enabled">When off, the exposure is exactly <see cref="ColorGrading.Exposure"/>.</param>
/// <param name="Strength">
/// How far it goes: 1 makes every scene equally bright, so night looks like day; 0 changes nothing.
/// </param>
/// <param name="Compensation">Makes the result brighter or darker, in stops: each doubles or halves it.</param>
/// <param name="Least">The lowest exposure it may choose.</param>
/// <param name="Most">The highest exposure it may choose, which limits how far into the dark one sees.</param>
/// <param name="BrightenSeconds">Roughly how long getting used to the dark takes; 0 for at once.</param>
/// <param name="DarkenSeconds">Roughly how long getting used to bright light takes; 0 for at once.</param>
public sealed record AutoExposure(
    bool Enabled = true,
    f32 Strength = 0.6f,
    f32 Compensation = 0f,
    f32 Least = 0.1f,
    f32 Most = 12f,
    f32 BrightenSeconds = 1.5f,
    f32 DarkenSeconds = 0.5f);
