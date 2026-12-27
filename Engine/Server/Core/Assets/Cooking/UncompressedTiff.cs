using System.Buffers.Binary;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>
/// Reads baseline TIFFs that are uncompressed, 8 bits per sample and interleaved. ImageSharp rejects such files when
/// an extra sample is tagged "unspecified" (<c>ExtraSamples = 0</c>), which Photoshop writes for mask maps. Here
/// 1 sample is grey, 2 grey and alpha, 3 RGB, 4 RGBA; samples past the fourth are ignored.
/// </summary>
public static class UncompressedTiff
{
    private const u16 TagWidth = 256, TagHeight = 257, TagBitsPerSample = 258, TagCompression = 259,
        TagStripOffsets = 273, TagSamplesPerPixel = 277, TagRowsPerStrip = 278, TagStripByteCounts = 279,
        TagPlanarConfiguration = 284;

    /// <returns>RGBA8 rows, top to bottom.</returns>
    public static (u8[] Rgba, i32 Width, i32 Height) Read(ReadOnlySpan<u8> file)
    {
        var little = file.Length >= 8 && file[0] == 'I' && file[1] == 'I';
        if (file.Length < 8 || (!little && !(file[0] == 'M' && file[1] == 'M')) || U16(file[2..], little) != 42)
            throw new InvalidDataException("Not a TIFF file.");

        var ifd = (i32)U32(file[4..], little);
        var entries = U16(file[ifd..], little);
        var tags = new Dictionary<u16, u32[]>();
        for (var i = 0; i < entries; i++)
        {
            var entry = file.Slice(ifd + 2 + i * 12, 12);
            tags[U16(entry, little)] = Values(file, entry, little);
        }

        u32 Single(u16 tag, u32? fallback = null) => tags.TryGetValue(tag, out var v) ? v[0]
            : fallback ?? throw new InvalidDataException($"TIFF tag {tag} is missing.");

        var width = (i32)Single(TagWidth);
        var height = (i32)Single(TagHeight);
        var samples = (i32)Single(TagSamplesPerPixel, 1);
        if (Single(TagCompression, 1) != 1) throw new NotSupportedException("Only uncompressed TIFFs are supported.");
        if (Single(TagPlanarConfiguration, 1) != 1) throw new NotSupportedException("Only interleaved TIFFs are supported.");
        if (samples < 1) throw new InvalidDataException("TIFF without samples.");
        if (tags.TryGetValue(TagBitsPerSample, out var bits) && bits.Any(b => b != 8))
            throw new NotSupportedException("Only 8-bit TIFF samples are supported.");

        var offsets = tags[TagStripOffsets];
        var counts = tags[TagStripByteCounts];
        var rowsPerStrip = (i32)Math.Min(Single(TagRowsPerStrip, (u32)height), (u32)height);
        var rowBytes = width * samples;
        var rgba = new u8[width * height * 4];
        for (var strip = 0; strip < offsets.Length; strip++)
        {
            var firstRow = strip * rowsPerStrip;
            var rows = Math.Min(rowsPerStrip, height - firstRow);
            if ((long)counts[strip] < (long)rows * rowBytes || offsets[strip] + (long)rows * rowBytes > file.Length)
                throw new InvalidDataException($"TIFF strip {strip} is truncated.");

            var source = file.Slice((i32)offsets[strip], rows * rowBytes);
            for (var t = 0; t < rows * width; t++)
            {
                var texel = source.Slice(t * samples, samples);
                var target = rgba.AsSpan((firstRow * width + t) * 4, 4);
                var grey = samples < 3;
                target[0] = texel[0];
                target[1] = grey ? texel[0] : texel[1];
                target[2] = grey ? texel[0] : texel[2];
                target[3] = samples switch { 2 => texel[1], >= 4 => texel[3], _ => 255 };
            }
        }

        return (rgba, width, height);
    }

    private static u32[] Values(ReadOnlySpan<u8> file, ReadOnlySpan<u8> entry, bool little)
    {
        var type = U16(entry[2..], little);
        var count = (i32)U32(entry[4..], little);
        var size = type switch { 3 => 2, 4 => 4, _ => 0 }; // SHORT, LONG; other types are not needed here
        if (size == 0) return [];
        var data = count * size <= 4 ? entry.Slice(8, 4) : file[(i32)U32(entry[8..], little)..];
        var values = new u32[count];
        for (var i = 0; i < count; i++)
            values[i] = size == 2 ? U16(data[(i * 2)..], little) : U32(data[(i * 4)..], little);
        return values;
    }

    private static u16 U16(ReadOnlySpan<u8> s, bool little) =>
        little ? BinaryPrimitives.ReadUInt16LittleEndian(s) : BinaryPrimitives.ReadUInt16BigEndian(s);

    private static u32 U32(ReadOnlySpan<u8> s, bool little) =>
        little ? BinaryPrimitives.ReadUInt32LittleEndian(s) : BinaryPrimitives.ReadUInt32BigEndian(s);
}
