namespace Engine.Client.Renderer;

/// <summary>Shadows of point lights, in Forward+ and the visibility buffer only.</summary>
/// <param name="Lights">
/// How many lights can have a shadow at once; the ones that look largest get them. Maps take about 0.9 MB per light.
/// </param>
/// <param name="FadeSeconds">How long a light takes to come on once its shadow map is drawn.</param>
/// <param name="HoldSeconds">How long a light in view at least keeps a shadow it got, and goes without one it lost.</param>
/// <param name="MapsPerFrame">
/// The most maps drawn per frame, six views each. Those of moving lights take turns when there are more.
/// </param>
public sealed record LightShadows(
    bool Enabled = true,
    i32 Lights = 168,
    f32 FadeSeconds = 0.3f,
    f32 HoldSeconds = 4f,
    i32 MapsPerFrame = 4);
