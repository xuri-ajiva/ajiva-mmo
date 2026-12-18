namespace Client.Renderer;

/// <summary>Screen-space ambient occlusion and indirect light for the Forward+ path.</summary>
/// <param name="Enabled">When off, the lit pass gets full visibility and no indirect light.</param>
/// <param name="Radius">How far from a pixel occluders and light sources are searched, in metres.</param>
/// <param name="Thickness">
/// How deep every visible surface is assumed to be, in metres; light passes behind that.
/// </param>
public sealed record IndirectLighting(bool Enabled = true, f32 Radius = 1.5f, f32 Thickness = 0.5f);
