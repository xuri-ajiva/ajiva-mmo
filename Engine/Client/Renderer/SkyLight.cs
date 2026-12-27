namespace Engine.Client.Renderer;

/// <summary>The sky around the scene, calculated from where the <see cref="Sun"/> stands.</summary>
/// <param name="Enabled">Off, the background is plain and only <c>AmbientColor</c> lights what the lights don't reach.</param>
/// <param name="Brightness">Scales its light, background and reflections included; 1 is as bright as the sun makes it.</param>
/// <param name="Overcast">
/// From 0 for a clear sky to 1 for clouds that cover all of it: grey, brightest straight up, and no direct sun.
/// </param>
public sealed record SkyLight(bool Enabled = true, f32 Brightness = 1f, f32 Overcast = 0f);
