using System.Buffers.Binary;
using Engine.Common.Core.Assets;
using Engine.Server.Core.Assets;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Common.Assets;

public sealed class DdsFileTests
{
    [Theory]
    [InlineData(TextureKind.Color, 99u)]
    [InlineData(TextureKind.Data, 98u)]
    [InlineData(TextureKind.Normal, 83u)]
    [InlineData(TextureKind.Single, 80u)]
    public void A_cooked_texture_becomes_a_dds_with_the_same_mip_bytes(TextureKind kind, u32 dxgiFormat)
    {
        var rgba = new u8[1024 * 512 * 4];
        new Random(1).NextBytes(rgba);
        var texture = TextureCooker.Cook(rgba, 1024, 512, kind, new TextureCookOptions(0));
        var store = new MemoryBlobStore();
        using var file = new MemoryStream();

        DdsFile.Write(texture.Write(new CookSession(store)), blob => BlobContent.Read(store, blob), file);

        var dds = file.ToArray();
        Assert.Equal("DDS "u8, dds.AsSpan(0, 4));
        Assert.Equal((512u, 1024u, 11u), (U32(12), U32(16), U32(28)));
        Assert.Equal("DX10"u8, dds.AsSpan(84, 4));
        Assert.Equal(dxgiFormat, U32(128));
        Assert.Equal([.. texture.LargeMips[0], .. texture.LargeMips[1], .. texture.First.AsSpan(TextureBlobHeader.Size)],
            dds.AsSpan(DdsFile.HeaderSize));

        u32 U32(i32 offset) => BinaryPrimitives.ReadUInt32LittleEndian(dds.AsSpan(offset));
    }

    [Fact]
    public void Anything_but_a_texture_is_refused_before_a_byte_is_written()
    {
        using var file = new MemoryStream();

        Assert.Throws<InvalidDataException>(() => DdsFile.Write([new AssetBlob(AssetChannels.Render, 0, default, 64)],
            _ => new u8[64], file));

        Assert.Equal(0, file.Length);
    }
}
