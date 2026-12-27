using System.Buffers.Binary;
using System.Numerics;

namespace Engine.Common.Core.Assets;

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
/// Header of a cooked texture. The texture's first blob is this header followed by its small mip levels, those up to
/// <see cref="SmallMipSize"/>, largest first. Each larger level is a blob of its own (<see cref="MipVariant"/>) with
/// nothing but the level, so that clients load only those they need. Levels are tightly packed in rows of 4x4 blocks
/// (or texels for uncompressed formats), ready for <c>queue.writeTexture</c>.
/// </summary>
/// <remarks>
/// A GPU texture can begin at any level from 0 to <see cref="LargeMips"/>. WebGPU wants its first level to be a multiple
/// of 4 on both sides if it is block compressed, so the largest is a multiple of <see cref="SizeStep"/>.
/// </remarks>
/// <param name="Width">Of level 0, wherever that is stored.</param>
/// <param name="MipCount">Of the whole texture.</param>
/// <param name="LargeMips">How many of the levels have their own blobs.</param>
/// <param name="LargeMipsHash">
/// Part of a hash over those, or 0 if there are none. With it the first blob, by which clients know the texture, changes
/// whenever another does.
/// </param>
public readonly record struct TextureBlobHeader(TextureBlobFormat Format, u32 Width, u32 Height, u32 MipCount,
    u32 LargeMips = 0, u64 LargeMipsHash = 0)
{
    /// <summary>The longer edge of the largest level in the first blob.</summary>
    public const u32 SmallMipSize = 256;

    /// <summary>"ATEX" little-endian.</summary>
    public const u32 Magic = 0x58455441;

    public const u16 Version = 2;

    /// <summary>Magic, version, format, width, height, mip count, large mips and their hash.</summary>
    public const i32 Size = 4 + 2 + 2 + 4 + 4 + 4 + 4 + 8;

    /// <summary>The <see cref="AssetBlob.Variant"/> of a large level's blob.</summary>
    public static u64 MipVariant(u32 level) => 0x4D49_5000u + level;

    /// <summary>The blob of a large level among those of its texture.</summary>
    /// <exception cref="InvalidDataException">It is missing or has the wrong size.</exception>
    public AssetBlob LargeMip(IReadOnlyList<AssetBlob> blobs, u32 level)
    {
        foreach (var blob in blobs)
            if (blob.Variant == MipVariant(level) && blob.ContentSize == MipBytes(level)) return blob;
        throw new InvalidDataException($"The texture has no blob of {MipBytes(level)} bytes for mip {level}.");
    }

    /// <summary>How many levels of a texture with this longer edge are large.</summary>
    public static u32 LargeMipsOf(u32 longerEdge) =>
        longerEdge <= SmallMipSize ? 0 : (u32)BitOperations.Log2((longerEdge - 1) / SmallMipSize) + 1;

    /// <summary>What the size of a block-compressed texture is a multiple of, so that it can begin at any of its large levels.</summary>
    public static u32 SizeStep(u32 largeMips) => 4u << (i32)largeMips;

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

    /// <summary>Bytes of a level and all smaller ones.</summary>
    public u64 BytesFrom(u32 level)
    {
        u64 bytes = 0;
        for (var i = level; i < MipCount; i++) bytes += MipBytes(i);
        return bytes;
    }

    /// <summary>Offset of a small mip level from the start of the first blob.</summary>
    public u64 MipOffset(u32 level) => Size + BytesFrom(LargeMips) - BytesFrom(level);

    /// <summary>Size of the first blob.</summary>
    public u64 BlobBytes => MipOffset(MipCount);

    public void Write(Span<u8> destination)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..], (u16)Format);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..], Width);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..], Height);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[16..], MipCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[20..], LargeMips);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[24..], LargeMipsHash);
    }

    /// <summary>Reads and validates a header; <paramref name="blobLength"/> is that of the first blob.</summary>
    public static TextureBlobHeader Read(ReadOnlySpan<u8> source, u64 blobLength)
    {
        if (source.Length < Size || BinaryPrimitives.ReadUInt32LittleEndian(source) != Magic)
            throw new InvalidDataException("Not a texture blob.");
        if (BinaryPrimitives.ReadUInt16LittleEndian(source[4..]) is var version && version != Version)
            throw new InvalidDataException($"Texture blob version {version}, expected {Version}. Cook the texture again.");

        var header = new TextureBlobHeader(
            (TextureBlobFormat)BinaryPrimitives.ReadUInt16LittleEndian(source[6..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[12..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[20..]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[24..]));

        if (!Enum.IsDefined(header.Format) || header.Format == TextureBlobFormat.None)
            throw new InvalidDataException($"Unknown texture format {(u16)header.Format}.");
        if (header.Width == 0 || header.Height == 0)
            throw new InvalidDataException("Texture blob has an empty size.");
        if (header.MipCount == 0 || header.MipCount > FullMipCount(header.Width, header.Height) || header.LargeMips >= header.MipCount)
            throw new InvalidDataException($"Texture blob has {header.MipCount} mip levels, {header.LargeMips} of them large.");
        if (IsBlockCompressed(header.Format) && SizeStep(header.LargeMips) is var step
            && (header.Width % step != 0 || header.Height % step != 0))
            throw new InvalidDataException($"Compressed texture {header.Width}x{header.Height} is not a multiple of {step}.");
        if (header.BlobBytes != blobLength)
            throw new InvalidDataException($"Texture blob is {blobLength} bytes, its header describes {header.BlobBytes}.");
        return header;
    }
}
