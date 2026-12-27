namespace Engine.Client.Renderer;

/// <summary>
/// Surfaces mirror what is on the screen, found by following rays through the depth buffer. Where a ray leaves the
/// screen or passes behind something, the reflection probes and the sky fill in. Not with deferred.
/// </summary>
/// <param name="Enabled">When off, surfaces mirror only probes and the sky.</param>
/// <param name="MaxRoughness">
/// Rougher surfaces mirror only probes and the sky, whose blurred copies look much the same there. Fades out over the last
/// quarter.
/// </param>
/// <param name="Thickness">How deep things on the screen are assumed to be where they face the camera, in metres; rays pass behind that.</param>
/// <param name="MaxSteps">How many cells of the depth pyramid a ray may cross before it is given up.</param>
/// <param name="Frames">
/// How many frames are averaged: more is calmer, but slower to follow what changes.
/// </param>
public sealed record Reflections(
    bool Enabled = false,
    f32 MaxRoughness = 0.4f,
    f32 Thickness = 0.8f,
    u32 MaxSteps = 96,
    u32 Frames = 32);
