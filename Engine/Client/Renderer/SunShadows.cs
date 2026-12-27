namespace Engine.Client.Renderer;

/// <summary>Cascaded shadow maps for the first directional light, not with deferred.</summary>
/// <param name="CascadeCount">1 to <see cref="Shadows.ShadowCascades.MaxCount"/>; each is one more shadow-map render.</param>
/// <param name="MaxDistance">How far from the camera shadows reach, in metres; they fade out before it.</param>
/// <param name="SplitLambda">
/// Where the cascades split: 0 spaces them evenly, 1 logarithmically (more resolution close to the camera).
/// </param>
/// <param name="MapSize">Texels per side of each cascade's map.</param>
/// <param name="DepthBias">How far receivers move toward the light before the test, in texels of their cascade.</param>
/// <param name="NormalOffset">
/// How far receivers move along their normal before the test, in texels, scaled by how steeply the light grazes them.
/// </param>
/// <param name="FilterRadius">The least blur of an edge, in texels.</param>
/// <param name="BlendFraction">The share of each cascade, at its far end, that fades into the next one.</param>
/// <param name="CacheMargin">
/// How much larger than its slice each cascade is, as a share of its radius: the camera can move that far before the
/// cascade moves and its cached map is drawn again, at the price of that much resolution.
/// </param>
/// <param name="SunAngle">
/// How wide the sun looks, in degrees: edges get softer the further their caster is. 0 makes all of them equally sharp;
/// the real sun spans 0.53.
/// </param>
/// <param name="ColoredGlass">
/// Transparent meshes tint the sunlight that passes through them. Costs one small map per cascade they reach.
/// </param>
/// <param name="MaxRedrawsPerFrame">
/// Maximum cached cascades redrawn in a single frame when the camera or sun moves (1 to
/// <see cref="Shadows.ShadowCascades.MaxCount"/>). Deferred cascades keep their previous map until their turn so frame
/// spikes stay bounded; uninitialized cascades still draw immediately.
/// </param>
public sealed record SunShadows(
    bool Enabled = true,
    u32 CascadeCount = 4,
    f32 MaxDistance = 80f,
    f32 SplitLambda = 0.75f,
    u32 MapSize = 2048,
    f32 DepthBias = 1f,
    f32 NormalOffset = 1.5f,
    u32 FilterRadius = 1,
    f32 BlendFraction = 0.15f,
    f32 CacheMargin = 0.1f,
    f32 SunAngle = 0.53f,
    bool ColoredGlass = true,
    u32 MaxRedrawsPerFrame = 1);
