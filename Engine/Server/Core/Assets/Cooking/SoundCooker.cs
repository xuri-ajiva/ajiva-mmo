using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using Engine.Common.Core.Assets;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>
/// Cooks a WAV file into an <see cref="AssetType.Sound"/> asset. What differs from the defaults is in a file next to
/// it, for <c>shot.wav</c> in <c>shot.sound.json</c>:
/// <code>{ "near": 5, "far": 250, "volume": 0.8, "mono": true }</code>
/// It is at full volume up to <c>near</c> meters and can't be heard from <c>far</c> on. <c>mono</c> mixes both channels,
/// which halves the asset: a sound in the world comes from one point and is mixed when it is loaded otherwise.
/// </summary>
/// <remarks>
/// The key is the file's place, for example <c>content/sounds/shot/sound</c> (<see cref="IdOf"/>).
/// </remarks>
public sealed class SoundCooker(CookSession session, SourceFiles files)
{
    public const string WavSuffix = ".wav";
    public const string SettingsSuffix = ".sound.json";

    /// <summary>Clients keep a sound in memory as a whole, 200 KB for each second and channel.</summary>
    public const i32 MaxSeconds = 60;

    /// <summary>Sounds with more are reduced to it; nobody hears the difference. Others stay as they are.</summary>
    private const i32 MaxSampleRate = 48000;

    private static readonly JsonSerializerOptions SettingsOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly string _prefix = Path.GetFileName(files.Root).ToLowerInvariant();

    private sealed record Settings(f32 Near = 2, f32 Far = 100, f32 Volume = 1, bool Mono = false);

    public static bool IsSound(string path) => path.EndsWith(WavSuffix, StringComparison.OrdinalIgnoreCase) ||
                                               path.EndsWith(SettingsSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The WAV file of a sound that is named by either of its files.</summary>
    public static string WavOf(string path) => path.EndsWith(SettingsSuffix, StringComparison.OrdinalIgnoreCase)
        ? path[..^SettingsSuffix.Length] + WavSuffix
        : path;

    /// <param name="folder">Name of the source folder.</param>
    /// <param name="relative">Path of the WAV file below it, with forward slashes.</param>
    public static AssetId IdOf(string folder, string relative) =>
        AssetId.FromKey($"{folder}/{relative[..^WavSuffix.Length]}/sound".ToLowerInvariant());

    /// <param name="path">The WAV file, or its settings.</param>
    /// <exception cref="InvalidDataException">One of the files is missing, malformed or not possible.</exception>
    public AssetId Cook(string path)
    {
        var wav = Path.GetFullPath(WavOf(path));
        var relative = files.Relative(wav);
        if (!File.Exists(wav)) throw new InvalidDataException($"Sound {wav} does not exist.");
        if (relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new InvalidDataException($"Sound {wav} is outside the source folder {files.Root}.");

        var settings = ReadSettings(wav[..^WavSuffix.Length] + SettingsSuffix);
        var id = IdOf(_prefix, relative);
        var blob = Cook(relative, WavFile.Read(relative, File.ReadAllBytes(wav)), settings);
        session.Add(new AssetEntry(id, AssetType.Sound, Path.GetFileNameWithoutExtension(wav),
            [session.WriteBlob(AssetChannels.Audio, 0, blob)], []));
        return id;
    }

    private Settings ReadSettings(string path)
    {
        if (!File.Exists(path)) return new Settings();
        var relative = files.Relative(path);
        try
        {
            var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), SettingsOptions)
                           ?? throw new InvalidDataException($"{relative} is empty.");
            if (SoundBlobHeader.Problem(settings.Near, settings.Far, settings.Volume) is { } problem)
                throw new InvalidDataException($"{relative}: {problem}");
            return settings;
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{relative}: {e.Message}", e);
        }
    }

    private static u8[] Cook(string name, WavData wav, Settings settings)
    {
        if (wav.Frames > (i64)MaxSeconds * wav.SampleRate)
            throw new InvalidDataException($"{name} is longer than {MaxSeconds} s. Long tracks aren't possible yet.");

        var channels = wav.Channels;
        if (channels.Any(channel => channel.Any(sample => !f32.IsFinite(sample))))
            throw new InvalidDataException($"{name} has samples that are no numbers.");
        if (settings.Mono && channels.Length == 2)
            channels = [[.. channels[0].Zip(channels[1], (left, right) => (left + right) / 2)]];
        var sampleRate = Math.Min(wav.SampleRate, MaxSampleRate);
        if (sampleRate != wav.SampleRate) channels = [.. channels.Select(channel => Reduce(channel, wav.SampleRate, sampleRate))];

        // Louder samples than 16 bits can hold are scaled down, and back up by the volume.
        var peak = Math.Max(1, channels.Max(channel => channel.Max(Math.Abs)));
        var header = new SoundBlobHeader((u32)channels.Length, (u32)sampleRate, (u32)channels[0].Length, settings.Near,
            settings.Far, settings.Volume * peak);
        if (SoundBlobHeader.Problem(header.Near, header.Far, header.Volume) is { } problem)
            throw new InvalidDataException($"{name} has a peak of {peak}: {problem}");

        var blob = new u8[header.BlobBytes];
        header.Write(blob);
        var place = SoundBlobHeader.Size;
        foreach (var channel in channels)
        {
            foreach (var sample in channel)
            {
                BinaryPrimitives.WriteInt16LittleEndian(blob.AsSpan(place), (i16)MathF.Round(sample / peak * i16.MaxValue));
                place += sizeof(i16);
            }
        }

        return blob;
    }

    /// <summary>
    /// Goes to a lower sample rate without what that can't hold, which would be heard as wrong tones. The end leads back
    /// to the start, so sounds that repeat still do so without a click.
    /// </summary>
    internal static f32[] Reduce(ReadOnlySpan<f32> samples, i32 from, i32 to)
    {
        // Zero crossings of the filter on each side, and where it begins relative to the highest possible frequency.
        const i32 crossings = 32;
        const f64 passed = 0.94;
        var result = new f32[Math.Max(1, (i32)Math.Round((f64)samples.Length * to / from))];
        var step = (f64)samples.Length / result.Length;
        var cutoff = passed * to / from;
        var reach = crossings / cutoff;
        for (var i = 0; i < result.Length; i++)
        {
            var center = i * step;
            f64 sum = 0, weights = 0;
            for (var j = (i32)Math.Ceiling(center - reach); j <= center + reach; j++)
            {
                var x = (j - center) * cutoff;
                var window = 0.42 + 0.5 * Math.Cos(Math.PI * x / crossings) + 0.08 * Math.Cos(2 * Math.PI * x / crossings);
                var weight = window * (x == 0 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x));
                sum += weight * samples[(j % samples.Length + samples.Length) % samples.Length];
                weights += weight;
            }

            result[i] = (f32)(sum / weights);
        }

        return result;
    }
}
