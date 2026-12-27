using Ajiva.Native;
using Engine.Common.Core.Assets;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>
/// Encodes and decodes whole RGBA8 images to BC4, BC5 and BC7 through the native <c>ajiva_bcenc</c> library
/// (bc7enc_rdo). Rows of blocks are encoded in parallel.
/// </summary>
public static unsafe class BcEncoder
{
    private const i32 TexelsPerBlock = 16;
    private const i32 BlockTexelBytes = TexelsPerBlock * 4;

    private static readonly Lazy<bool> AbiChecked = new(() => BcEnc.AbiVersionOfLibrary() == BcEnc.AbiVersion
        ? true
        : throw new InvalidOperationException($"{BcEnc.Library} has ABI version {BcEnc.AbiVersionOfLibrary()}, " +
            $"expected {BcEnc.AbiVersion}. Rebuild it with Engine/Native/build.cs."));

    /// <summary>Bytes of the encoded image: rows of 4x4 blocks covering the image, partial blocks included.</summary>
    public static i32 EncodedBytes(TextureBlobFormat format, i32 width, i32 height) =>
        BlocksX(width) * BlocksY(height) * (i32)TextureBlobHeader.UnitBytes(format);

    /// <summary>
    /// Encodes <paramref name="rgba"/> (width * height texels, rows top to bottom). Texels past the right and bottom
    /// edge of a partial block repeat the edge.
    /// </summary>
    /// <param name="bc7UberLevel">0 (fast) to 4 (best); only used for BC7.</param>
    public static void Encode(TextureBlobFormat format, ReadOnlySpan<u8> rgba, i32 width, i32 height,
        Span<u8> destination, i32 bc7UberLevel = 1)
    {
        CheckImage(rgba, width, height);
        var unitBytes = (i32)TextureBlobHeader.UnitBytes(format);
        if (!TextureBlobHeader.IsBlockCompressed(format))
            throw new ArgumentException($"{format} is not block compressed.", nameof(format));
        if (destination.Length < EncodedBytes(format, width, height))
            throw new ArgumentException("Destination is too small.", nameof(destination));
        _ = AbiChecked.Value;

        var blocksX = BlocksX(width);
        fixed (u8* source = rgba)
        fixed (u8* target = destination)
        {
            nint sourceAddress = (nint)source, targetAddress = (nint)target;
            Parallel.For(0, BlocksY(height), () => new u8[blocksX * BlockTexelBytes], (blockRow, _, texels) =>
            {
                GatherBlockRow(new ReadOnlySpan<u8>((u8*)sourceAddress, width * height * 4), width, height, blockRow,
                    texels);
                var row = (u8*)targetAddress + (nint)blockRow * blocksX * unitBytes;
                fixed (u8* blockTexels = texels)
                {
                    switch (format)
                    {
                        case TextureBlobFormat.Bc7RgbaUnorm:
                            BcEnc.EncodeBc7(row, blockTexels, (u32)blocksX, (u32)bc7UberLevel, 0);
                            break;
                        case TextureBlobFormat.Bc7RgbaUnormSrgb:
                            BcEnc.EncodeBc7(row, blockTexels, (u32)blocksX, (u32)bc7UberLevel, 1);
                            break;
                        case TextureBlobFormat.Bc5RgUnorm:
                            BcEnc.EncodeBc5(row, blockTexels, (u32)blocksX);
                            break;
                        case TextureBlobFormat.Bc4RUnorm:
                            BcEnc.EncodeBc4(row, blockTexels, (u32)blocksX);
                            break;
                    }
                }

                return texels;
            }, _ => { });
        }
    }

    /// <summary>Decodes an encoded image back to RGBA8, for tests and previews.</summary>
    public static void Decode(TextureBlobFormat format, ReadOnlySpan<u8> blocks, i32 width, i32 height,
        Span<u8> rgba)
    {
        CheckImage(rgba, width, height);
        if (blocks.Length < EncodedBytes(format, width, height))
            throw new ArgumentException("Not enough block data.", nameof(blocks));
        _ = AbiChecked.Value;

        var blocksX = BlocksX(width);
        var unitBytes = (i32)TextureBlobHeader.UnitBytes(format);
        var texels = new u8[blocksX * BlockTexelBytes];
        for (var blockRow = 0; blockRow < BlocksY(height); blockRow++)
        {
            var row = blocks.Slice(blockRow * blocksX * unitBytes, blocksX * unitBytes);
            fixed (u8* source = row)
            fixed (u8* target = texels)
            {
                switch (format)
                {
                    case TextureBlobFormat.Bc7RgbaUnorm or TextureBlobFormat.Bc7RgbaUnormSrgb:
                        if (BcEnc.DecodeBc7(target, source, (u32)blocksX) == 0)
                            throw new InvalidDataException($"Invalid BC7 block in block row {blockRow}.");
                        break;
                    case TextureBlobFormat.Bc5RgUnorm:
                        BcEnc.DecodeBc5(target, source, (u32)blocksX);
                        break;
                    case TextureBlobFormat.Bc4RUnorm:
                        BcEnc.DecodeBc4(target, source, (u32)blocksX);
                        break;
                    default:
                        throw new ArgumentException($"{format} is not block compressed.", nameof(format));
                }
            }

            ScatterBlockRow(texels, width, height, blockRow, rgba);
        }
    }

    private static i32 BlocksX(i32 width) => (width + 3) / 4;
    private static i32 BlocksY(i32 height) => (height + 3) / 4;

    private static void CheckImage(ReadOnlySpan<u8> rgba, i32 width, i32 height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (rgba.Length < width * height * 4)
            throw new ArgumentException($"Image data is smaller than {width}x{height} RGBA8.", nameof(rgba));
    }

    private static void GatherBlockRow(ReadOnlySpan<u8> rgba, i32 width, i32 height, i32 blockRow, Span<u8> texels)
    {
        for (var bx = 0; bx < BlocksX(width); bx++)
        for (var y = 0; y < 4; y++)
        {
            var sourceY = Math.Min(blockRow * 4 + y, height - 1);
            for (var x = 0; x < 4; x++)
            {
                var sourceX = Math.Min(bx * 4 + x, width - 1);
                rgba.Slice((sourceY * width + sourceX) * 4, 4)
                    .CopyTo(texels.Slice(bx * BlockTexelBytes + (y * 4 + x) * 4, 4));
            }
        }
    }

    private static void ScatterBlockRow(ReadOnlySpan<u8> texels, i32 width, i32 height, i32 blockRow, Span<u8> rgba)
    {
        for (var bx = 0; bx < BlocksX(width); bx++)
        for (var y = 0; y < 4; y++)
        {
            var targetY = blockRow * 4 + y;
            if (targetY >= height) break;
            for (var x = 0; x < 4; x++)
            {
                var targetX = bx * 4 + x;
                if (targetX >= width) break;
                texels.Slice(bx * BlockTexelBytes + (y * 4 + x) * 4, 4).CopyTo(rgba.Slice((targetY * width + targetX) * 4, 4));
            }
        }
    }
}
