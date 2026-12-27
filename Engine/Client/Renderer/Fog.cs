using System.Numerics;

namespace Engine.Client.Renderer;

/// <summary>
/// Haze that hides what is far away and shows the light passing through it: beams of sun through windows, colored ones
/// through glass, a glow around lamps.
/// </summary>
/// <param name="Density">
/// How much of the light it takes per metre at <paramref name="Height"/>: at 0.02 a third is left after 50 m.
/// </param>
/// <param name="Height">Where it is as dense as <paramref name="Density"/> says, in metres; above it thins out.</param>
/// <param name="Falloff">How many metres further up only a third of it is left. Large for fog that reaches up high.</param>
/// <param name="Color">What of the light it scatters on, linear: below 1 it swallows the rest.</param>
/// <param name="Anisotropy">
/// From -0.9 to 0.9, where it scatters light to: 0 in all directions, higher further on ahead, so it glows when looking
/// towards the sun.
/// </param>
/// <param name="Distance">
/// How far beams and lamps show in it, in metres. Further away it is calculated without shadows. The shorter, the finer.
/// </param>
/// <param name="SunStrength">Scales the sun's light in it; 1 is physically based.</param>
/// <param name="LampStrength">Scales the light of lamps in it; 1 is physically based.</param>
/// <param name="SkyStrength">
/// Scales the sky's light in it; 1 is physically based outdoors. Rooms get it too, so there less looks better.
/// </param>
/// <param name="StartDistance">How far from the camera the air stays clear before fog begins, in metres.</param>
/// <param name="FadeDistance">
/// How many metres past <paramref name="StartDistance"/> the fog takes to reach its full density; 0 starts at full
/// density right away.
/// </param>
/// <param name="TemporalBlend">
/// Share of the previous frame's fog grid to reuse (0 to 0.95). Smooths beams and distant lamps without blurring
/// geometry; 0 disables history.
/// </param>
/// <param name="BeamSaturation">
/// Pushes the color saturation of sun beams passing through stained glass: 1 is physically based, above 1 makes colored
/// beams pop, 0 desaturates them.
/// </param>
/// <param name="Patchiness">
/// How unevenly it hangs in the air: 0 is the same everywhere, 1 is banks twice as dense as <paramref name="Density"/>
/// with clear air between them. Only up to <paramref name="Distance"/>; further away and in reflections it is even.
/// </param>
/// <param name="PatchSize">About how large the largest banks are, in metres. Finer wisps come with them.</param>
/// <param name="Wind">Carries the banks along, in metres per second.</param>
public sealed record Fog(
    bool Enabled = false,
    f32 Density = 0.02f,
    f32 Height = 0f,
    f32 Falloff = 15f,
    Vector3? Color = null,
    f32 Anisotropy = 0.5f,
    f32 Distance = 80f,
    f32 SunStrength = 1f,
    f32 LampStrength = 1f,
    f32 SkyStrength = 1f,
    f32 StartDistance = 0f,
    f32 FadeDistance = 0f,
    f32 TemporalBlend = 0.9f,
    f32 BeamSaturation = 1f,
    f32 Patchiness = 0f,
    f32 PatchSize = 14f,
    Vector3 Wind = default);
