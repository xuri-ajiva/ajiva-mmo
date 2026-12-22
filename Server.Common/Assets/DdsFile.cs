using System.Buffers.Binary;
using Common.Assets;

namespace Server.Common.Assets;

/// <summary>
/// Writes cooked textures as DDS files for image tools. DDS stores all mips one after another, largest first, and each
/// like a texture blob does, so the compressed blocks are copied as they are.
/// </summary>
public static class DdsFile
{
    /// <summary>Magic, DDS_HEADER and DDS_HEADER_DXT10.</summary>
    public const i32 HeaderSize = 4 + 124 + 20;

    /// <param name="blobs">Those of the texture; the first has the header.</param>
    /// <exception cref="InvalidDataException">They are not a texture, or not all of it.</exception>
    public static void Write(IReadOnlyList<AssetBlob> blobs, Func<AssetBlob, Stream> open, Stream destination)
    {
        using var first = open(blobs[0]);
        Span<u8> source = stackalloc u8[TextureBlobHeader.Size];
        first.ReadExactly(source);
        var texture = TextureBlobHeader.Read(source, blobs[0].Size);
        Span<u8> header = stackalloc u8[HeaderSize];
        WriteHeader(texture, header);
        destination.Write(header);
        for (var level = 0u; level < texture.LargeMips; level++)
        {
            using var mip = open(texture.LargeMip(blobs, level));
            mip.CopyTo(destination);
        }

        first.CopyTo(destination);
    }

    private static void WriteHeader(TextureBlobHeader texture, Span<u8> destination)
    {
        const u32 caps = 0x1, height = 0x2, width = 0x4, pitch = 0x8, pixelFormat = 0x1000, mipCount = 0x20000,
            linearSize = 0x80000;
        const u32 capsTexture = 0x1000, capsComplex = 0x8, capsMipMap = 0x400000;
        var compressed = TextureBlobHeader.IsBlockCompressed(texture.Format);

        destination.Clear();
        "DDS "u8.CopyTo(destination);
        Put(destination, 4, 124);
        Put(destination, 8, caps | height | width | pixelFormat | mipCount | (compressed ? linearSize : pitch));
        Put(destination, 12, texture.Height);
        Put(destination, 16, texture.Width);
        Put(destination, 20, compressed ? (u32)texture.MipBytes(0) : texture.BytesPerRow(0));
        Put(destination, 28, texture.MipCount);

        // The pixel format only says that the real one is in the DX10 header.
        Put(destination, 76, 32);
        Put(destination, 80, 0x4);
        "DX10"u8.CopyTo(destination[84..]);
        Put(destination, 108, capsTexture | (texture.MipCount > 1 ? capsComplex | capsMipMap : 0));

        Put(destination, 128, DxgiFormat(texture.Format));
        Put(destination, 132, 3); // 2D texture
        Put(destination, 140, 1); // array size

        static void Put(Span<u8> header, i32 offset, u32 value) =>
            BinaryPrimitives.WriteUInt32LittleEndian(header[offset..], value);
    }

    private static u32 DxgiFormat(TextureBlobFormat format) => format switch
    {
        TextureBlobFormat.Rgba8Unorm => 28,
        TextureBlobFormat.Rgba8UnormSrgb => 29,
        TextureBlobFormat.Bc4RUnorm => 80,
        TextureBlobFormat.Bc5RgUnorm => 83,
        TextureBlobFormat.Bc7RgbaUnorm => 98,
        TextureBlobFormat.Bc7RgbaUnormSrgb => 99,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };
}
