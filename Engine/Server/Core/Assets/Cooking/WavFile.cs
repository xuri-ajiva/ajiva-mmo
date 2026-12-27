using System.Buffers.Binary;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>The samples of a WAV file, from -1 to 1. Files with 32-bit float can go beyond that.</summary>
/// <param name="Channels">One or two of the same length.</param>
public sealed record WavData(i32 SampleRate, f32[][] Channels)
{
    public i32 Frames => Channels[0].Length;
}

/// <summary>Reads and writes WAV files with one or two channels.</summary>
public static class WavFile
{
    private const u16 Pcm = 1, Float = 3, Extensible = 0xFFFE;

    /// <summary>Reads PCM with 8, 16, 24 or 32 bits, or 32-bit float.</summary>
    /// <exception cref="InvalidDataException">It is no such file or cut off.</exception>
    public static WavData Read(string name, ReadOnlySpan<u8> file)
    {
        if (file.Length < 12 || !file.StartsWith("RIFF"u8) || !file[8..].StartsWith("WAVE"u8))
            throw new InvalidDataException($"{name} is not a WAV file.");

        ReadOnlySpan<u8> format = default;
        for (var rest = file[12..]; rest.Length >= 8;)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(rest[4..]);
            if (size > rest.Length - 8) throw new InvalidDataException($"{name} is cut off.");
            var chunk = rest.Slice(8, (i32)size);
            if (rest.StartsWith("fmt "u8)) format = chunk;
            else if (rest.StartsWith("data"u8)) return Decode(name, format, chunk);
            // Chunks begin at even places, but some programs leave the last one without its padding.
            rest = rest[Math.Min(rest.Length, 8 + (i32)size + (i32)(size & 1))..];
        }

        throw new InvalidDataException($"{name} has no samples.");
    }

    private static WavData Decode(string name, ReadOnlySpan<u8> format, ReadOnlySpan<u8> data)
    {
        if (format.Length < 16) throw new InvalidDataException($"{name} doesn't say which format it has.");
        var encoding = BinaryPrimitives.ReadUInt16LittleEndian(format);
        // The real one is then at the start of a GUID.
        if (encoding == Extensible && format.Length >= 26) encoding = BinaryPrimitives.ReadUInt16LittleEndian(format[24..]);
        var channels = BinaryPrimitives.ReadUInt16LittleEndian(format[2..]);
        var sampleRate = BinaryPrimitives.ReadInt32LittleEndian(format[4..]);
        var bits = BinaryPrimitives.ReadUInt16LittleEndian(format[14..]);

        if (channels is not (1 or 2)) throw new InvalidDataException($"{name} has {channels} channels, 1 or 2 are possible.");
        if (sampleRate <= 0) throw new InvalidDataException($"{name} has a sample rate of {sampleRate}.");
        if ((encoding, bits) is not ((Pcm, 8 or 16 or 24 or 32) or (Float, 32)))
            throw new InvalidDataException($"{name} has format {encoding} with {bits} bits, PCM and 32-bit float are possible.");

        var frameBytes = channels * bits / 8;
        var frames = data.Length / frameBytes;
        if (frames == 0) throw new InvalidDataException($"{name} is empty.");
        var samples = new f32[channels][];
        for (var channel = 0; channel < channels; channel++)
        {
            samples[channel] = new f32[frames];
            for (var i = 0; i < frames; i++)
                samples[channel][i] = Sample(data[(i * frameBytes + channel * bits / 8)..], encoding, bits);
        }

        return new WavData(sampleRate, samples);
    }

    private static f32 Sample(ReadOnlySpan<u8> bytes, u16 encoding, u16 bits) => (encoding, bits) switch
    {
        (Float, _) => BinaryPrimitives.ReadSingleLittleEndian(bytes),
        (_, 8) => (bytes[0] - 128) / 128f,
        (_, 16) => BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32768f,
        (_, 24) => (bytes[0] << 8 | bytes[1] << 16 | bytes[2] << 24) / 2147483648f,
        _ => BinaryPrimitives.ReadInt32LittleEndian(bytes) / 2147483648f,
    };

    /// <summary>Makes a file with 32-bit float samples.</summary>
    /// <param name="samples">Of all channels in turn.</param>
    public static u8[] Write(ReadOnlySpan<f32> samples, i32 sampleRate, i32 channels)
    {
        const i32 headerBytes = 44;
        var dataBytes = samples.Length * sizeof(f32);
        var file = new u8[headerBytes + dataBytes];
        "RIFF"u8.CopyTo(file);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), file.Length - 8);
        "WAVEfmt "u8.CopyTo(file.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(20), Float);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(22), (u16)channels);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(24), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(28), sampleRate * channels * sizeof(f32));
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(32), (u16)(channels * sizeof(f32)));
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(34), 32);
        "data"u8.CopyTo(file.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(40), dataBytes);
        for (var i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(file.AsSpan(headerBytes + i * sizeof(f32)), samples[i]);
        return file;
    }
}
