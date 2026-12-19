namespace Client.Renderer;

/// <summary>Turns linear scene light into screen colors. The values are the ones the compositor shader tests.</summary>
public enum ToneMapper : u32
{
    /// <summary>Cuts off at 1; for checking values, not for looking at.</summary>
    Clamp = 0,

    /// <summary>Khronos PBR Neutral: base colors stay true, highlights roll off to white.</summary>
    PbrNeutral = 1,

    /// <summary>AgX: film-like, bright colors turn towards white.</summary>
    AgX = 2,
}

/// <param name="Exposure">
/// Multiplies the scene light before tone mapping. At the default a white matt surface facing the morning sun is just white.
/// </param>
public sealed record ColorGrading(f32 Exposure = ColorGrading.DefaultExposure, ToneMapper ToneMapper = ToneMapper.PbrNeutral)
{
    public const f32 DefaultExposure = 1.6f;
}
