namespace Engine.Client.Renderer;

/// <summary>
/// Fine, soft rain that falls everywhere around the camera and drifts with the <see cref="Fog.Wind"/>. It knows of no
/// roofs, so mood zones inside of buildings should set it to 0. What it wets is up to the materials.
/// </summary>
/// <param name="Strength">How dense it is, from 0 for none to 1.</param>
public sealed record Rain(f32 Strength = 0);
