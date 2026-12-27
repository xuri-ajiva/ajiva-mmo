using BitMiracle.LibTiff.Classic;
using Engine.Common.Core.Assets;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Common.Assets;

public sealed class TextureCookerTests
{
    /// <summary>Smooth gradients plus a little seeded noise: typical texture content.</summary>
    private static u8[] SampleImage(i32 width, i32 height)
    {
        var random = new Random(1234);
        var rgba = new u8[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var i = (y * width + x) * 4;
            rgba[i] = (u8)(x * 255 / (width - 1));
            rgba[i + 1] = (u8)(y * 255 / (height - 1));
            rgba[i + 2] = (u8)Math.Clamp(128 + random.Next(-8, 9), 0, 255);
            rgba[i + 3] = 255;
        }

        return rgba;
    }

    private static f64 Psnr(ReadOnlySpan<u8> expected, ReadOnlySpan<u8> actual, i32 channels)
    {
        f64 sum = 0;
        var count = 0;
        for (var i = 0; i < expected.Length; i += 4)
        for (var c = 0; c < channels; c++)
        {
            var d = expected[i + c] - actual[i + c];
            sum += d * d;
            count++;
        }

        return sum == 0 ? f64.PositiveInfinity : 10 * Math.Log10(255.0 * 255.0 / (sum / count));
    }

    private static u8[] RoundTrip(TextureBlobFormat format, u8[] rgba, i32 width, i32 height)
    {
        var blocks = new u8[BcEncoder.EncodedBytes(format, width, height)];
        BcEncoder.Encode(format, rgba, width, height, blocks);
        var decoded = new u8[rgba.Length];
        BcEncoder.Decode(format, blocks, width, height, decoded);
        return decoded;
    }

    private static TextureBlobHeader HeaderOf(TextureBlobs texture) =>
        TextureBlobHeader.Read(texture.First, (u64)texture.First.Length);

    /// <summary>Decodes one mip level of a cooked texture.</summary>
    private static (u8[] Rgba, i32 Width, i32 Height) DecodeMip(TextureBlobs texture, u32 mip)
    {
        var header = HeaderOf(texture);
        var width = (i32)TextureBlobHeader.MipWidth(header.Width, mip);
        var height = (i32)TextureBlobHeader.MipHeight(header.Height, mip);
        var rgba = new u8[width * height * 4];
        var bytes = mip < header.LargeMips
            ? texture.LargeMips[mip]
            : texture.First.AsSpan((i32)header.MipOffset(mip), (i32)header.MipBytes(mip));
        BcEncoder.Decode(header.Format, bytes, width, height, rgba);
        return (rgba, width, height);
    }

    [Theory]
    [InlineData(TextureBlobFormat.Bc7RgbaUnormSrgb, 4, 38)]
    [InlineData(TextureBlobFormat.Bc7RgbaUnorm, 4, 38)]
    [InlineData(TextureBlobFormat.Bc5RgUnorm, 2, 40)]
    [InlineData(TextureBlobFormat.Bc4RUnorm, 1, 40)]
    public void Encoded_blocks_decode_close_to_the_source(TextureBlobFormat format, i32 channels, f64 minPsnr)
    {
        var rgba = SampleImage(64, 32);

        var decoded = RoundTrip(format, rgba, 64, 32);

        Assert.True(Psnr(rgba, decoded, channels) >= minPsnr, $"PSNR {Psnr(rgba, decoded, channels):F1} dB");
    }

    [Fact]
    public void Partial_blocks_at_the_edge_encode_and_decode()
    {
        // A 10x6 crop of the usual sample, so the content is as smooth as in the full-size test.
        var full = SampleImage(64, 32);
        var rgba = new u8[10 * 6 * 4];
        for (var y = 0; y < 6; y++)
            full.AsSpan(y * 64 * 4, 10 * 4).CopyTo(rgba.AsSpan(y * 10 * 4));

        var decoded = RoundTrip(TextureBlobFormat.Bc7RgbaUnorm, rgba, 10, 6);

        Assert.True(Psnr(rgba, decoded, 4) >= 38, $"PSNR {Psnr(rgba, decoded, 4):F1} dB");
    }

    [Fact]
    public void A_cooked_blob_has_a_full_mip_chain_and_a_size_rounded_up_to_blocks()
    {
        var texture = TextureCooker.Cook(SampleImage(30, 18), 30, 18, TextureKind.Color);

        var header = HeaderOf(texture);
        Assert.Equal(new TextureBlobHeader(TextureBlobFormat.Bc7RgbaUnormSrgb, 32, 20, 6), header);
        Assert.Empty(texture.LargeMips);
        Assert.Equal(16u * 8 * 5, header.BytesPerRow(0) * header.RowCount(0));
        Assert.Equal(16u, header.MipBytes(5)); // 1x1 is one block
    }

    [Theory]
    [InlineData(256, 256, 256u, 256u, 0u)]
    [InlineData(257, 100, 264u, 104u, 1u)]
    [InlineData(600, 300, 608u, 304u, 2u)]
    [InlineData(1024, 4, 1024u, 16u, 2u)]
    public void Mips_above_the_small_ones_get_their_own_blobs(i32 width, i32 height, u32 cookedWidth, u32 cookedHeight, u32 large)
    {
        var texture = TextureCooker.Cook(SampleImage(width, height), width, height, TextureKind.Data, new TextureCookOptions(0));

        var header = HeaderOf(texture);
        Assert.Equal((cookedWidth, cookedHeight, large), (header.Width, header.Height, header.LargeMips));
        Assert.Equal((i32)large, texture.LargeMips.Length);
        Assert.Equal((u64)texture.Bytes, TextureBlobHeader.Size + header.BytesFrom(0));
        for (var level = 0u; level < header.MipCount; level++)
        {
            if (level < large) Assert.Equal((u64)texture.LargeMips[level].Length, header.MipBytes(level));
            var (mip, mipWidth, mipHeight) = DecodeMip(texture, level);
            if (mipWidth < 64 || mipHeight < 64) break;
            Assert.True(Psnr(SampleImage(mipWidth, mipHeight), mip, 2) > 36, $"mip {level}: {Psnr(SampleImage(mipWidth, mipHeight), mip, 2):F1} dB");
        }
    }

    [Fact]
    public void The_first_blob_changes_with_the_large_mips()
    {
        var options = new TextureCookOptions(0);
        var rgba = SampleImage(512, 512);
        var before = TextureCooker.Cook(rgba, 512, 512, TextureKind.Data, options);
        for (var c = 0; c < 3; c++) (rgba[c], rgba[8 + c]) = (0, 255);
        var changed = TextureCooker.Cook(rgba, 512, 512, TextureKind.Data, options);

        Assert.NotEqual(before.LargeMips[0], changed.LargeMips[0]);
        Assert.NotEqual(HeaderOf(before).LargeMipsHash, HeaderOf(changed).LargeMipsHash);
    }

    [Theory]
    [InlineData(0.5f)]
    [InlineData(0.8f)]
    public void Cutouts_keep_their_area_in_the_mips(f32 cutoff)
    {
        // Wires one texel thin, at uneven distances.
        const i32 size = 256;
        var random = new Random(1);
        var lines = Enumerable.Range(0, size).Select(_ => random.Next(6) == 0).ToArray();
        var rgba = new u8[size * size * 4];
        for (var i = 0; i < size * size; i++)
        {
            var wire = lines[i % size] || lines[i / size];
            u8[] texel = [90, 160, 40, wire ? (u8)255 : (u8)0];
            texel.CopyTo(rgba.AsSpan(i * 4));
        }

        var kept = TextureCooker.Cook(rgba, size, size, TextureKind.Color, new TextureCookOptions(AlphaCutoff: cutoff));
        var averaged = TextureCooker.Cook(rgba, size, size, TextureKind.Color, new TextureCookOptions(0, AlphaCutoff: null));

        var area = Above(kept, 0);
        Assert.True(Above(averaged, 3) < area / 3, $"{Above(averaged, 3):P0} of the averaged mip is left, of {area:P0}");
        for (var mip = 1u; mip < 5; mip++) Assert.InRange(Above(kept, mip), area - 0.05, area + 0.05);

        f64 Above(TextureBlobs texture, u32 mip)
        {
            var (texels, width, height) = DecodeMip(texture, mip);
            var above = 0;
            for (var y = 0; y < height * 4; y++)
            for (var x = 0; x < width * 4; x++)
            {
                var (fx, fy) = ((x % 4 + 0.5f) / 4, (y % 4 + 0.5f) / 4);
                var top = Alpha(x / 4, y / 4) * (1 - fx) + Alpha(x / 4 + 1, y / 4) * fx;
                var bottom = Alpha(x / 4, y / 4 + 1) * (1 - fx) + Alpha(x / 4 + 1, y / 4 + 1) * fx;
                if (top * (1 - fy) + bottom * fy >= cutoff * 255) above++;
            }

            return above / (f64)(width * height * 16);

            f32 Alpha(i32 x, i32 y) => texels[(y % height * width + x % width) * 4 + 3];
        }
    }

    [Fact]
    public void Colour_mips_are_averaged_in_linear_light()
    {
        // One-texel black and white checkerboard: half the light, which is sRGB 188, not 128.
        var rgba = new u8[8 * 8 * 4];
        for (var i = 0; i < 64; i++)
        {
            var white = ((i % 8) + (i / 8)) % 2 == 0;
            rgba.AsSpan(i * 4, 4).Fill(white ? (u8)255 : (u8)0);
            rgba[i * 4 + 3] = 255;
        }

        var (mip, _, _) = DecodeMip(TextureCooker.Cook(rgba, 8, 8, TextureKind.Color), 1);

        for (var i = 0; i < mip.Length; i += 4)
            Assert.InRange(mip[i], 185, 191);
    }

    [Fact]
    public void Transparent_texels_do_not_tint_colour_mips()
    {
        // Invisible red next to opaque blue: the mip is half-transparent blue, not purple.
        var rgba = new u8[8 * 8 * 4];
        for (var i = 0; i < 64; i++)
        {
            var visible = ((i % 8) + (i / 8)) % 2 == 0;
            u8[] texel = visible ? [0, 0, 255, 255] : [255, 0, 0, 0];
            texel.CopyTo(rgba.AsSpan(i * 4));
        }

        var (mip, _, _) = DecodeMip(TextureCooker.Cook(rgba, 8, 8, TextureKind.Color), 1);

        for (var i = 0; i < mip.Length; i += 4)
        {
            Assert.InRange(mip[i], 0, 4);
            Assert.InRange(mip[i + 2], 250, 255);
            Assert.InRange(mip[i + 3], 124, 131);
        }
    }

    [Fact]
    public void Normal_mips_stay_unit_length()
    {
        // Alternating normals tilted 45 degrees left and right average to straight up after renormalising.
        var rgba = new u8[8 * 8 * 4];
        for (var i = 0; i < 64; i++)
        {
            u8[] texel = i % 2 == 0 ? [218, 128, 218, 255] : [37, 128, 218, 255];
            texel.CopyTo(rgba.AsSpan(i * 4));
        }

        var (mip, _, _) = DecodeMip(TextureCooker.Cook(rgba, 8, 8, TextureKind.Normal), 1);

        for (var i = 0; i < mip.Length; i += 4)
        {
            Assert.InRange(mip[i], 124, 132);
            Assert.InRange(mip[i + 1], 124, 132);
        }
    }

    [Fact]
    public void A_header_that_does_not_match_the_blob_length_is_rejected()
    {
        var blob = TextureCooker.Cook(SampleImage(16, 16), 16, 16, TextureKind.Data).First;

        Assert.Throws<InvalidDataException>(() => TextureBlobHeader.Read(blob, (u64)blob.Length - 1));
        blob[0] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => TextureBlobHeader.Read(blob, (u64)blob.Length));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(64, true)]
    public void Alpha_counts_as_a_cutout_only_beyond_a_few_texels(i32 cutTexels, bool expected)
    {
        var rgba = new u8[64 * 64 * 4];
        rgba.AsSpan().Fill(255);
        for (var i = 0; i < cutTexels; i++) rgba[i * 4 + 3] = 0;

        Assert.Equal(expected, TextureCooker.HasCutout(rgba));
    }

    [Theory]
    [InlineData(Compression.NONE, 4, new u8[] { 10, 200, 30, 50 })]
    [InlineData(Compression.ADOBE_DEFLATE, 4, new u8[] { 10, 200, 30, 50 })]
    [InlineData(Compression.LZW, 3, new u8[] { 10, 200, 30, 255 })]
    public void Decode_reads_tiffs_without_premultiplying_alpha(Compression compression, i32 samples, u8[] expected)
    {
        var dir = Directory.CreateTempSubdirectory("ajiva-tiff-");
        try
        {
            var path = Path.Combine(dir.FullName, "sample.tif");
            using (var tiff = Tiff.Open(path, "w")!)
            {
                tiff.SetField(TiffTag.IMAGEWIDTH, 2);
                tiff.SetField(TiffTag.IMAGELENGTH, 2);
                tiff.SetField(TiffTag.SAMPLESPERPIXEL, samples);
                tiff.SetField(TiffTag.BITSPERSAMPLE, 8);
                tiff.SetField(TiffTag.ORIENTATION, Orientation.TOPLEFT);
                tiff.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG);
                tiff.SetField(TiffTag.PHOTOMETRIC, Photometric.RGB);
                tiff.SetField(TiffTag.COMPRESSION, compression);
                if (samples == 4)
                    tiff.SetField(TiffTag.EXTRASAMPLES, 1, new[] { (u16)ExtraSample.UNSPECIFIED });

                var row = new u8[2 * samples];
                for (var x = 0; x < 2; x++)
                    expected.AsSpan(0, samples).CopyTo(row.AsSpan(x * samples));
                tiff.WriteScanline(row, 0);
                tiff.WriteScanline(row, 1);
            }

            var (rgba, width, height) = TextureCooker.Decode(path);
            Assert.Equal((2, 2), (width, height));
            for (var i = 0; i < 4; i++)
                Assert.Equal(expected, rgba[(i * 4)..(i * 4 + 4)]);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(32, 16, 8, 8u, 4u)]
    [InlineData(20, 10, 12, 12u, 8u)]
    [InlineData(32, 16, 0, 32u, 16u)]
    public void Max_resolution_caps_larger_textures_and_can_be_disabled(
        i32 width, i32 height, i32 maxResolution, u32 expectedWidth, u32 expectedHeight)
    {
        var header = HeaderOf(TextureCooker.Cook(SampleImage(width, height), width, height, TextureKind.Color,
            new TextureCookOptions(Bc7UberLevel: 0, MaxResolution: maxResolution)));

        Assert.Equal((expectedWidth, expectedHeight), (header.Width, header.Height));
    }
}
