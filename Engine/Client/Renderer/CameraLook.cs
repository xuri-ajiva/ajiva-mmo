namespace Engine.Client.Renderer;

/// <summary>
/// What a real lens and sensor do to a picture, and renders lack: those are evenly bright and clean up to the corners. All 0
/// for none. The overlay stays as it is.
/// </summary>
/// <param name="Vignette">How much darker the corners are, from 0 to below 1.</param>
/// <param name="Fringe">How far red and blue are apart in the corners, as a share of the picture's size: 0.001 is a cheap lens.</param>
/// <param name="Sharpness">Brings out fine detail as phones do, from 0 to about 1. Limited, so that bright edges get no wide halos.</param>
/// <param name="Grain">Noise of the sensor, strongest in dark and middle tones: 0.02 is clean, 0.08 a phone at night.</param>
/// <param name="Softness">Smooths the steps at edges, most of all between something dark and a lamp behind it, where multisampling
/// can't: from 0 to 1. It takes a little sharpness from everything, as a lens does.</param>
public sealed record CameraLook(f32 Vignette = 0, f32 Fringe = 0, f32 Sharpness = 0, f32 Grain = 0, f32 Softness = 0);
