using System.Buffers.Binary;
using Xunit;

namespace Client.Audio.Tests;

public class WavFileTests
{
    [Fact]
    public void WrittenFileIsReadAgain()
    {
        var sound = WavFile.Read("test", WavFile.Write([0.1f, -0.2f, 0.3f, -0.4f], 44100, 2));

        Assert.Equal((44100, 2, true), (sound.SampleRate, sound.Frames, sound.IsStereo));
        Assert.Equal([0.1f, 0.3f], sound.Left);
        Assert.Equal([-0.2f, -0.4f], sound.Right);
        Assert.Equal(-0.05f, sound.Mono[0], 1e-6f);
    }

    [Theory]
    [InlineData(8, new u8[] { 0, 128, 192 })]
    [InlineData(16, new u8[] { 0, 128, 0, 0, 0, 64 })]
    [InlineData(24, new u8[] { 0, 0, 128, 0, 0, 0, 0, 0, 64 })]
    [InlineData(32, new u8[] { 0, 0, 0, 128, 0, 0, 0, 0, 0, 0, 0, 64 })]
    public void PcmIsRead(i32 bits, u8[] data)
    {
        Assert.Equal([-1, 0, 0.5f], WavFile.Read("test", File(1, bits, data)).Left);
        Assert.Equal([-1, 0, 0.5f], WavFile.Read("test", File(0xFFFE, bits, data)).Left);
    }

    [Fact]
    public void FilesThatAreNoSoundAreRefused()
    {
        var file = File(1, 16, [0, 0, 1, 1]);
        Assert.Throws<InvalidDataException>(() => WavFile.Read("empty", []));
        Assert.Throws<InvalidDataException>(() => WavFile.Read("cut", file.AsSpan(0, file.Length - 1)));
        Assert.Throws<InvalidDataException>(() => WavFile.Read("no samples", File(1, 16, [])));
        Assert.Throws<InvalidDataException>(() => WavFile.Read("unknown format", File(85, 16, [0, 0])));
        Assert.Throws<InvalidDataException>(() => WavFile.Read("no data", file.AsSpan(0, 12)));
    }

    /// <summary>One channel, with a chunk of odd size that a reader has to skip.</summary>
    private static u8[] File(i32 encoding, i32 bits, u8[] data)
    {
        var format = new u8[encoding == 0xFFFE ? 40 : 16];
        BinaryPrimitives.WriteUInt16LittleEndian(format, (u16)encoding);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(format.AsSpan(4), 48000);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(14), (u16)bits);
        if (format.Length == 40) BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(24), 1);
        u8[] chunks = [.. Chunk("fmt "u8, format), .. Chunk("LIST"u8, [1, 2, 3]), .. Chunk("data"u8, data)];
        return [.. "RIFF"u8, .. Size(chunks.Length + 4), .. "WAVE"u8, .. chunks];

        static u8[] Size(i32 size)
        {
            var bytes = new u8[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, size);
            return bytes;
        }

        static u8[] Chunk(ReadOnlySpan<u8> name, u8[] content) =>
            [.. name, .. Size(content.Length), .. content, .. new u8[content.Length % 2]];
    }
}
