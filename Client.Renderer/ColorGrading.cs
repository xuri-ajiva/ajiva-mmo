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
/// <param name="Contrast">A power of the finished picture: above 1 its middle gets darker, while black and white stay.</param>
/// <param name="Saturation">How far the finished picture's colors are from gray: 0 is gray, 1 leaves them.</param>
public sealed record ColorGrading(f32 Exposure = ColorGrading.DefaultExposure, ToneMapper ToneMapper = ToneMapper.PbrNeutral,
    f32 Contrast = 1, f32 Saturation = 1)
{
    public const f32 DefaultExposure = 1.6f;
}
