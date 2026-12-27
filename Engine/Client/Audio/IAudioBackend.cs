using System.Numerics;
using System.Runtime.InteropServices;

namespace Engine.Client.Audio;

/// <summary>The values are those of ajiva_mixer.h, which also says what each needs.</summary>
public enum AudioCommandKind : u32
{
    Reset = 0,
    Play = 1,
    Loop = 2,
    Change = 3,
    Stop = 4,
    Listener = 5,
    Volume = 6,
}

/// <summary>What the mixer is told, laid out like <c>ajiva_audio_command</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct AudioCommand
{
    public AudioCommandKind Kind;
    public u32 Sound;
    public u32 Loop;
    public u32 InWorld;
    public Vector3 Position;
    public f32 Volume;
    public Vector3 Right;
    public f32 Pitch;
}

/// <param name="Output">What it plays on, for people.</param>
/// <param name="Period">What the device takes at once.</param>
/// <param name="Latency">From mixing a sound until the device plays it. Null if unknown.</param>
/// <param name="Underruns">How often the device ran out of sound, which is audible. Null if unknown.</param>
/// <param name="HeardVoices">Sounds that are heard right now.</param>
/// <param name="TrackedVoices">Sounds that are playing, heard or not.</param>
/// <param name="DroppedSounds">Sounds that were cut off or never played because there were too many.</param>
public sealed record AudioStats(string Output, i32 SampleRate, TimeSpan Period, TimeSpan? Latency, i64? Underruns,
    i32 HeardVoices, i32 TrackedVoices, i64 DroppedSounds);

/// <summary>
/// Runs the mixer and brings what it mixes to the ears. <see cref="AudioPlayer"/> makes one call at a time.
/// </summary>
/// <remarks>
/// It may stop and start again at any time, for example when a device is unplugged. Commands that got lost are no
/// problem then: <see cref="AudioPlayer"/> sends everything that still counts again.
/// </remarks>
public interface IAudioBackend
{
    /// <summary>Whether something takes the commands right now.</summary>
    bool IsRunning { get; }

    /// <summary>Null while there is nothing to play on.</summary>
    AudioStats? Stats { get; }

    /// <summary>Makes a sound known to the mixer. It stays loaded.</summary>
    /// <param name="index">Counts up from 0.</param>
    /// <returns>False if the mixer has no place for more.</returns>
    bool TryAddSound(u32 index, Sound sound);

    /// <returns>False if fewer than <paramref name="keepFree"/> places in the queue would be left after it.</returns>
    bool TrySubmit(in AudioCommand command, u32 keepFree);
}
