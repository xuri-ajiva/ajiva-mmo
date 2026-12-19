namespace Client.Renderer;

/// <summary>A clear sky around the scene, calculated from where the <see cref="Sun"/> stands.</summary>
/// <param name="Enabled">Off, the background is plain and only <c>AmbientColor</c> lights what the lights don't reach.</param>
/// <param name="Brightness">Scales its light, background and reflections included; 1 is as bright as the sun makes it.</param>
public sealed record SkyLight(bool Enabled = true, f32 Brightness = 1f);
