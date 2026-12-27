using System.Numerics;

namespace Engine.Client.Audio;

/// <summary>Where the ears are.</summary>
/// <param name="Right">Unit vector from the left ear to the right one.</param>
public readonly record struct AudioListener(Vector3 Position, Vector3 Right);

/// <summary>
/// Plays sounds. Every method may be called from any thread, returns at once and never fails because of the device: with
/// none, or with too much to play, sounds are left out.
/// </summary>
public interface IAudio
{
    /// <summary>Of everything, from 0. Above 1 loud scenes are compressed audibly.</summary>
    f32 Volume { get; set; }

    /// <summary>Silences everything and keeps the <see cref="Volume"/>. Sounds go on unheard, so loops are there again afterwards.</summary>
    bool Muted { get; set; }

    /// <summary>Set once per frame from the camera.</summary>
    void SetListener(AudioListener listener);

    /// <summary>Plays a sound once, the same in both ears and at any distance: the player's own weapon, the UI.</summary>
    /// <param name="pitch">Playback speed: 2 is an octave higher and half as long.</param>
    void Play(Sound sound, f32 volume = 1, f32 pitch = 1);

    /// <summary>Plays a sound once at a place in the world.</summary>
    void PlayAt(Sound sound, Vector3 position, f32 volume = 1, f32 pitch = 1);

    /// <summary>Repeats a sound until the returned loop is stopped.</summary>
    SoundLoop Loop(Sound sound, f32 volume = 1, f32 pitch = 1);

    /// <summary>
    /// Repeats a sound at a place in the world until the returned loop is stopped. Whoever starts it moves it along with
    /// <see cref="SoundLoop.Position"/>.
    /// </summary>
    SoundLoop LoopAt(Sound sound, Vector3 position, f32 volume = 1, f32 pitch = 1);
}

/// <summary>For clients without sound: those without a window, or when it is turned off.</summary>
public sealed class NoAudio : IAudio
{
    public f32 Volume { get; set; } = 1;
    public bool Muted { get; set; }

    public void SetListener(AudioListener listener)
    {
    }

    public void Play(Sound sound, f32 volume = 1, f32 pitch = 1)
    {
    }

    public void PlayAt(Sound sound, Vector3 position, f32 volume = 1, f32 pitch = 1)
    {
    }

    public SoundLoop Loop(Sound sound, f32 volume = 1, f32 pitch = 1) =>
        new(new Lock(), null, 0, 0, new VoiceState(null, volume, pitch));

    public SoundLoop LoopAt(Sound sound, Vector3 position, f32 volume = 1, f32 pitch = 1) =>
        new(new Lock(), null, 0, 0, new VoiceState(position, volume, pitch));
}
