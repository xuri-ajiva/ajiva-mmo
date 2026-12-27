namespace Engine.Client.Audio;

/// <summary>Section "Audio" of the client's settings.</summary>
public sealed record AudioConfiguration
{
    public const string Section = "Audio";

    public bool Enabled { get; init; } = true;

    /// <summary>Of everything at the start, see <see cref="IAudio.Volume"/>.</summary>
    public f32 Volume { get; init; } = 1;

    /// <summary>Whether it starts silent, see <see cref="IAudio.Muted"/>.</summary>
    public bool Muted { get; init; }

    /// <summary>How many sounds are heard at once, up to 256. Of more, the quietest are left out.</summary>
    public i32 MaxVoices { get; init; } = 64;

    /// <summary>Part of the name of the device to play on. Null for the default device, also when that changes.</summary>
    public string? Device { get; init; }

    /// <summary>
    /// How much sound is kept queued for the device, if it doesn't take more at once anyway. Less means less latency, and
    /// more that the sound doesn't break up when the computer is busy.
    /// </summary>
    public f32 QueueMilliseconds { get; init; } = 4;
}
