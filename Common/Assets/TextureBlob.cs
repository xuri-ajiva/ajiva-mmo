using System.Buffers.Binary;
using System.Numerics;

namespace Common.Assets;

/// <summary>GPU formats a cooked texture can have. The names match the WebGPU formats the client creates.</summary>
public enum TextureBlobFormat : u16
{
    None = 0,
    Rgba8Unorm,
    Rgba8UnormSrgb,
    Bc4RUnorm,
    Bc5RgUnorm,
    Bc7RgbaUnorm,
    Bc7RgbaUnormSrgb,
}

/// <summary>
/// Header of a cooked texture blob. The blob is this header followed by every mip level, largest first, each
/// tightly packed in rows of 4x4 blocks (or texels for uncompressed formats), ready for <c>queue.writeTexture</c>.
/// Block-compressed textures have a width and height that are multiples of 4, as WebGPU requires for mip 0.
/// </summary>
public readonly record struct TextureBlobHeader(TextureBlobFormat Format, u32 Width, u32 Height, u32 MipCount)
{
    /// <summary>"ATEX" little-endian.</summary>
    public const u32 Magic = 0x58455441;

    public const u16 Version = 1;

    /// <summary>Magic, version, format, width, height, mip count.</summary>
    public const i32 Size = 4 + 2 + 2 + 4 + 4 + 4;

    public static u32 FullMipCount(u32 width, u32 height) => (u32)BitOperations.Log2(Math.Max(width, height)) + 1;

    public static bool IsBlockCompressed(TextureBlobFormat format) => format is TextureBlobFormat.Bc4RUnorm
        or TextureBlobFormat.Bc5RgUnorm or TextureBlobFormat.Bc7RgbaUnorm or TextureBlobFormat.Bc7RgbaUnormSrgb;

    /// <summary>Bytes per 4x4 block for compressed formats, bytes per texel otherwise.</summary>
    public static u32 UnitBytes(TextureBlobFormat format) => format switch
    {
        TextureBlobFormat.Bc4RUnorm => 8,
        TextureBlobFormat.Bc5RgUnorm or TextureBlobFormat.Bc7RgbaUnorm or TextureBlobFormat.Bc7RgbaUnormSrgb => 16,
        TextureBlobFormat.Rgba8Unorm or TextureBlobFormat.Rgba8UnormSrgb => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    public static u32 MipWidth(u32 width, u32 level) => Math.Max(1, width >> (i32)level);
    public static u32 MipHeight(u32 height, u32 level) => Math.Max(1, height >> (i32)level);

    /// <summary>Bytes in one row as stored: a row of blocks for compressed formats, a row of texels otherwise.</summary>
    public u32 BytesPerRow(u32 level) => IsBlockCompressed(Format)
        ? (MipWidth(Width, level) + 3) / 4 * UnitBytes(Format)
        : MipWidth(Width, level) * UnitBytes(Format);

    /// <summary>Stored rows: rows of blocks for compressed formats, rows of texels otherwise.</summary>
    public u32 RowCount(u32 level) =>
        IsBlockCompressed(Format) ? (MipHeight(Height, level) + 3) / 4 : MipHeight(Height, level);

    public u64 MipBytes(u32 level) => (u64)BytesPerRow(level) * RowCount(level);

    /// <summary>Offset of a mip level from the start of the blob.</summary>
    public u64 MipOffset(u32 level)
    {
        u64 offset = Size;
        for (u32 i = 0; i < level; i++) offset += MipBytes(i);
        return offset;
    }

    public u64 BlobBytes => MipOffset(MipCount);

    public void Write(Span<u8> destination)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..], (u16)Format);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..], Width);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..], Height);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[16..], MipCount);
    }

    /// <summary>Reads and validates a header; <paramref name="blobLength"/> must cover every mip level.</summary>
    public static TextureBlobHeader Read(ReadOnlySpan<u8> source, u64 blobLength)
    {
        if (source.Length < Size || BinaryPrimitives.ReadUInt32LittleEndian(source) != Magic)
            throw new InvalidDataException("Not a texture blob.");
        if (BinaryPrimitives.ReadUInt16LittleEndian(source[4..]) is var version && version != Version)
            throw new InvalidDataException($"Texture blob version {version}, expected {Version}.");

        var header = new TextureBlobHeader(
            (TextureBlobFormat)BinaryPrimitives.ReadUInt16LittleEndian(source[6..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[12..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[16..]));

        if (!Enum.IsDefined(header.Format) || header.Format == TextureBlobFormat.None)
            throw new InvalidDataException($"Unknown texture format {(u16)header.Format}.");
        if (header.Width == 0 || header.Height == 0)
            throw new InvalidDataException("Texture blob has an empty size.");
        if (IsBlockCompressed(header.Format) && (header.Width % 4 != 0 || header.Height % 4 != 0))
            throw new InvalidDataException($"Compressed texture {header.Width}x{header.Height} is not a multiple of 4.");
        if (header.MipCount == 0 || header.MipCount > FullMipCount(header.Width, header.Height))
            throw new InvalidDataException($"Texture blob has {header.MipCount} mip levels.");
        if (header.BlobBytes != blobLength)
            throw new InvalidDataException($"Texture blob is {blobLength} bytes, its header describes {header.BlobBytes}.");
        return header;
    }
}
