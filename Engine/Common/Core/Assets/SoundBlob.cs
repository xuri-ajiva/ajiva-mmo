using System.Buffers.Binary;

namespace Engine.Common.Core.Assets;

/// <summary>
/// Header of a cooked short sound, which is whole in one blob: this header, then 16-bit samples, all of the left
/// channel before those of the right one.
/// </summary>
/// <param name="Channels">1 or 2.</param>
/// <param name="Frames">Samples per channel.</param>
/// <param name="Near">Up to this distance in meters it is at full volume.</param>
/// <param name="Far">From this distance on it can't be heard.</param>
/// <param name="Volume">What the samples have to be multiplied with.</param>
public readonly record struct SoundBlobHeader(u32 Channels, u32 SampleRate, u32 Frames, f32 Near, f32 Far, f32 Volume)
{
    /// <summary>"ASND" little-endian.</summary>
    public const u32 Magic = 0x444E5341;

    public const u16 Version = 1;

    /// <summary>Magic, version, channels, sample rate, frames, near, far and volume.</summary>
    public const i32 Size = 4 + 2 + 2 + 4 + 4 + 4 + 4 + 4;

    /// <summary>Volumes above it are mistakes: this is 40 dB louder than the samples.</summary>
    public const f32 MaxVolume = 100;

    public u64 BlobBytes => Size + (u64)Channels * Frames * sizeof(i16);

    public void Write(Span<u8> destination)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..], (u16)Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..], SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..], Frames);
        BinaryPrimitives.WriteSingleLittleEndian(destination[16..], Near);
        BinaryPrimitives.WriteSingleLittleEndian(destination[20..], Far);
        BinaryPrimitives.WriteSingleLittleEndian(destination[24..], Volume);
    }

    /// <summary>Reads and validates the header of a whole blob.</summary>
    /// <exception cref="InvalidDataException">It is no sound this version can read.</exception>
    public static SoundBlobHeader Read(ReadOnlySpan<u8> blob)
    {
        if (blob.Length < Size || BinaryPrimitives.ReadUInt32LittleEndian(blob) != Magic)
            throw new InvalidDataException("Not a sound blob.");
        if (BinaryPrimitives.ReadUInt16LittleEndian(blob[4..]) is var version && version != Version)
            throw new InvalidDataException($"Sound blob version {version}, expected {Version}. Cook the sound again.");

        var header = new SoundBlobHeader(
            BinaryPrimitives.ReadUInt16LittleEndian(blob[6..]),
            BinaryPrimitives.ReadUInt32LittleEndian(blob[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(blob[12..]),
            BinaryPrimitives.ReadSingleLittleEndian(blob[16..]),
            BinaryPrimitives.ReadSingleLittleEndian(blob[20..]),
            BinaryPrimitives.ReadSingleLittleEndian(blob[24..]));

        if (header.Channels is not (1 or 2)) throw new InvalidDataException($"Sound blob has {header.Channels} channels.");
        if (header.SampleRate is 0 or > i32.MaxValue || header.Frames == 0) throw new InvalidDataException("Sound blob is empty.");
        if (Problem(header.Near, header.Far, header.Volume) is { } problem) throw new InvalidDataException($"Sound blob: {problem}");
        if (header.BlobBytes != (u64)blob.Length)
            throw new InvalidDataException($"Sound blob is {blob.Length} bytes, its header describes {header.BlobBytes}.");
        return header;
    }

    /// <summary>What is wrong with these settings, or null.</summary>
    public static string? Problem(f32 near, f32 far, f32 volume) =>
        !(near > 0 && far > near && f32.IsFinite(far)) ? $"near ({near}) has to be above 0 and below far ({far})."
        : !(volume is >= 0 and <= MaxVolume) ? $"the volume ({volume}) has to be between 0 and {MaxVolume}."
        : null;

    /// <summary>The samples of a channel; <paramref name="blob"/> is the one this header was read from.</summary>
    public f32[] Samples(ReadOnlySpan<u8> blob, u32 channel)
    {
        var bytes = blob.Slice(Size + (i32)(channel * Frames) * sizeof(i16), (i32)Frames * sizeof(i16));
        var samples = new f32[Frames];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes[(i * sizeof(i16))..]) * Volume / i16.MaxValue;
        return samples;
    }
}
