using System.Numerics;
using BitMiracle.LibTiff.Classic;
using Engine.Common.Core.Assets;
using StbImageSharp;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>What a texture holds; decides its format and how its mips are filtered.</summary>
public enum TextureKind : u8
{
    /// <summary>
    /// sRGB colour with alpha (BC7 sRGB). Mips are averaged in linear light with premultiplied alpha, and cut-outs keep
    /// their area (<see cref="TextureCookOptions.AlphaCutoff"/>).
    /// </summary>
    Color,

    /// <summary>Linear data in up to four channels, such as packed masks (BC7 linear).</summary>
    Data,

    /// <summary>
    /// Tangent-space normal map: X and Y in BC5, mips renormalised. The shader rebuilds Z from X and Y.
    /// </summary>
    Normal,

    /// <summary>One linear channel, taken from R (BC4).</summary>
    Single,
}

/// <param name="Bc7UberLevel">0 (fast) to 4 (best quality).</param>
/// <param name="Mips">Whether to generate a full mip chain.</param>
/// <param name="MaxResolution">
/// Caps the longer edge when greater than 0, preserving the aspect ratio. 0 disables the cap.
/// </param>
/// <param name="AlphaCutoff">
/// The alpha below which materials cut a color texture out. Averaging thins out leaves and chains, so the alpha of each
/// mip is scaled until as much of it is above the cutoff as of the image. Null for textures that are blended.
/// </param>
public sealed record TextureCookOptions(i32 Bc7UberLevel = 1, bool Mips = true, i32 MaxResolution = 4096,
    f32? AlphaCutoff = 0.5f)
{
    public static TextureCookOptions Default { get; } = new();
}

/// <summary>The blobs of a texture, see <see cref="TextureBlobHeader"/>.</summary>
/// <param name="First">The header and the small mips.</param>
/// <param name="LargeMips">Largest first.</param>
public sealed record TextureBlobs(u8[] First, u8[][] LargeMips)
{
    public i64 Bytes => First.Length + LargeMips.Sum(mip => (i64)mip.Length);

    public IReadOnlyList<AssetBlob> Write(CookSession session) =>
    [
        session.WriteBlob(AssetChannels.Render, 0, First),
        .. LargeMips.Select((mip, level) => session.WriteBlob(AssetChannels.Render, TextureBlobHeader.MipVariant((u32)level), mip)),
    ];
}

/// <summary>
/// Turns RGBA8 images into textures (<see cref="TextureBlobHeader"/>): sizes rounded up to what splitting them needs, a
/// full mip chain, every level block compressed.
/// </summary>
public static class TextureCooker
{
    public static TextureBlobFormat FormatOf(TextureKind kind) => kind switch
    {
        TextureKind.Color => TextureBlobFormat.Bc7RgbaUnormSrgb,
        TextureKind.Data => TextureBlobFormat.Bc7RgbaUnorm,
        TextureKind.Normal => TextureBlobFormat.Bc5RgUnorm,
        TextureKind.Single => TextureBlobFormat.Bc4RUnorm,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    static TextureCooker()
    {
        // Suppress LibTiff stderr chatter on unknown Photoshop private tags.
        Tiff.SetErrorHandler(new SilentTiffErrorHandler());
    }

    /// <summary>Decodes an image file into RGBA8 rows, top to bottom.</summary>
    public static (u8[] Rgba, i32 Width, i32 Height) Decode(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is ".tif" or ".tiff")
            return DecodeTiff(path);

        using var stream = File.OpenRead(path);
        var image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);
        return (image.Data, image.Width, image.Height);
    }

    private static (u8[] Rgba, i32 Width, i32 Height) DecodeTiff(string path)
    {
        using var tiff = Tiff.Open(path, "r") ?? throw new InvalidDataException($"Could not open TIFF '{path}'.");
        var width = tiff.GetField(TiffTag.IMAGEWIDTH)?[0].ToInt()
            ?? throw new InvalidDataException($"TIFF '{path}' has no width.");
        var height = tiff.GetField(TiffTag.IMAGELENGTH)?[0].ToInt()
            ?? throw new InvalidDataException($"TIFF '{path}' has no height.");
        var samples = tiff.GetField(TiffTag.SAMPLESPERPIXEL)?[0].ToInt() ?? 1;
        var bits = tiff.GetField(TiffTag.BITSPERSAMPLE)?[0].ToInt() ?? 8;
        var planar = (PlanarConfig)(tiff.GetField(TiffTag.PLANARCONFIG)?[0].ToInt() ?? (i32)PlanarConfig.CONTIG);
        var photometric = (Photometric)(tiff.GetField(TiffTag.PHOTOMETRIC)?[0].ToInt() ?? (i32)Photometric.RGB);
        var orientation = (Orientation)(tiff.GetField(TiffTag.ORIENTATION)?[0].ToInt() ?? (i32)Orientation.TOPLEFT);

        // Read 8-bit contiguous scanlines directly so mask maps with ExtraSamples=0 aren't premultiplied or rejected.
        if (!tiff.IsTiled() && bits == 8 && planar == PlanarConfig.CONTIG && orientation == Orientation.TOPLEFT
            && photometric is Photometric.RGB or Photometric.MINISBLACK && samples >= 1)
        {
            var scanline = new u8[tiff.ScanlineSize()];
            var rgba = new u8[width * height * 4];
            var grey = samples < 3;
            for (var y = 0; y < height; y++)
            {
                if (!tiff.ReadScanline(scanline, y))
                    throw new InvalidDataException($"Failed to read scanline {y} of TIFF '{path}'.");

                var rowOut = y * width * 4;
                for (var x = 0; x < width; x++)
                {
                    var s = x * samples;
                    var o = rowOut + x * 4;
                    rgba[o] = scanline[s];
                    rgba[o + 1] = grey ? scanline[s] : scanline[s + 1];
                    rgba[o + 2] = grey ? scanline[s] : scanline[s + 2];
                    rgba[o + 3] = samples switch { 2 => scanline[s + 1], >= 4 => scanline[s + 3], _ => 255 };
                }
            }

            return (rgba, width, height);
        }

        var raster = new i32[width * height];
        if (!tiff.ReadRGBAImageOriented(width, height, raster, Orientation.TOPLEFT, true))
            throw new InvalidDataException($"Could not decode TIFF '{path}'.");

        var pixels = new u8[width * height * 4];
        for (var i = 0; i < raster.Length; i++)
        {
            var abgr = raster[i];
            var o = i * 4;
            pixels[o] = (u8)Tiff.GetR(abgr);
            pixels[o + 1] = (u8)Tiff.GetG(abgr);
            pixels[o + 2] = (u8)Tiff.GetB(abgr);
            pixels[o + 3] = (u8)Tiff.GetA(abgr);
        }

        return (pixels, width, height);
    }

    private sealed class SilentTiffErrorHandler : TiffErrorHandler
    {
        public override void WarningHandler(Tiff tif, string method, string format, params object[] args) { }
        public override void WarningHandlerExt(Tiff tif, object clientData, string method, string format, params object[] args) { }
    }

    /// <summary>
    /// Whether the alpha channel cuts shapes out (foliage, fences), so a material without its own alpha mode should
    /// be <see cref="AlphaMode.Mask"/>: more than 1 in 1000 texels below half alpha. A few soft edge texels don't count.
    /// </summary>
    public static bool HasCutout(ReadOnlySpan<u8> rgba)
    {
        var texels = rgba.Length / 4;
        var cut = 0;
        for (var i = 3; i < rgba.Length; i += 4)
            if (rgba[i] < 128) cut++;
        return cut * 1000L > texels;
    }

    public static TextureBlobs CookFile(string path, TextureKind kind, TextureCookOptions? options = null)
    {
        var (rgba, width, height) = Decode(path);
        return Cook(rgba, width, height, kind, options);
    }

    /// <param name="rgba">width * height RGBA8 texels, rows top to bottom.</param>
    public static TextureBlobs Cook(ReadOnlySpan<u8> rgba, i32 width, i32 height, TextureKind kind,
        TextureCookOptions? options = null)
    {
        options ??= TextureCookOptions.Default;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxResolution);
        if (rgba.Length != width * height * 4)
            throw new ArgumentException($"Expected {width * height * 4} bytes for {width}x{height} RGBA8.", nameof(rgba));

        var level = ToLinear(rgba, width, height, kind);
        var (levelWidth, levelHeight) = (width, height);
        var limit = options.MaxResolution > 0 ? options.MaxResolution : i32.MaxValue;
        while (Math.Max(levelWidth, levelHeight) / 2 >= limit)
            (level, levelWidth, levelHeight) = Downsample(level, levelWidth, levelHeight);

        var (cookedWidth, cookedHeight, largeMips) = SizeOf(levelWidth, levelHeight, limit, options.Mips);
        if ((cookedWidth, cookedHeight) != (levelWidth, levelHeight))
            level = Resample(level, levelWidth, levelHeight, cookedWidth, cookedHeight);
        (levelWidth, levelHeight) = (cookedWidth, cookedHeight);

        var header = new TextureBlobHeader(FormatOf(kind), (u32)cookedWidth, (u32)cookedHeight,
            options.Mips ? TextureBlobHeader.FullMipCount((u32)cookedWidth, (u32)cookedHeight) : 1, largeMips);
        var first = new u8[header.BlobBytes];
        var large = new u8[largeMips][];
        var cutoff = kind == TextureKind.Color && HasCutout(rgba) ? options.AlphaCutoff : null;
        var coverage = cutoff is { } cut ? Coverage(level, levelWidth, levelHeight, cut, 1) : 0;
        var texels = new u8[levelWidth * levelHeight * 4];
        for (u32 mip = 0; mip < header.MipCount; mip++)
        {
            var bytes = texels.AsSpan(0, levelWidth * levelHeight * 4);
            var alphaScale = mip > 0 && cutoff is { } c ? ScaleToCoverage(level, levelWidth, levelHeight, c, coverage) : 1;
            ToBytes(level, bytes, kind, alphaScale);
            var encoded = mip < largeMips
                ? large[mip] = new u8[header.MipBytes(mip)]
                : first.AsSpan((i32)header.MipOffset(mip), (i32)header.MipBytes(mip));
            BcEncoder.Encode(header.Format, bytes, levelWidth, levelHeight, encoded, options.Bc7UberLevel);

            if (mip + 1 < header.MipCount)
                (level, levelWidth, levelHeight) = Downsample(level, levelWidth, levelHeight);
        }

        (header with { LargeMipsHash = HashOf(large) }).Write(first);
        return new TextureBlobs(first, large);
    }

    /// <summary>The size an image is cooked in, and how many of its mips are large.</summary>
    private static (i32 Width, i32 Height, u32 LargeMips) SizeOf(i32 width, i32 height, i32 limit, bool mips)
    {
        var scale = Math.Min(1, (f64)limit / Math.Max(width, height));
        var largeMips = mips ? TextureBlobHeader.LargeMipsOf((u32)Math.Min(limit, Math.Max(width, height))) : 0;
        var step = (i32)TextureBlobHeader.SizeStep(largeMips);
        return (Round(width), Round(height), largeMips);

        i32 Round(i32 edge)
        {
            var up = ((i32)Math.Round(edge * scale) + step - 1) / step * step;
            return up <= limit ? up : Math.Max(step, limit / step * step);
        }
    }

    private static u64 HashOf(u8[][] mips)
    {
        if (mips.Length == 0) return 0;
        var hashes = new u8[mips.Length * BlobHash.Size];
        for (var i = 0; i < mips.Length; i++) BlobHash.Compute(mips[i]).CopyTo(hashes.AsSpan(i * BlobHash.Size));
        return BlobHash.Compute(hashes).W0;
    }

    /// <summary>
    /// The factor for the alpha of a mip that leaves <paramref name="coverage"/> of it above <paramref name="cutoff"/>.
    /// 1 if nothing or everything is above, because then there is no shape to keep.
    /// </summary>
    private static f32 ScaleToCoverage(Vector4[] level, i32 width, i32 height, f32 cutoff, f64 coverage)
    {
        if (coverage is 0 or 1) return 1;
        var (low, high) = (0f, 8f);
        for (var i = 0; i < 12; i++)
        {
            var scale = (low + high) / 2;
            if (Coverage(level, width, height, cutoff, scale) < coverage) low = scale;
            else high = scale;
        }

        return high;
    }

    /// <summary>How much of a repeating texture is above the cutoff where it is drawn, between its texels too.</summary>
    private static f64 Coverage(Vector4[] level, i32 width, i32 height, f32 cutoff, f32 alphaScale)
    {
        const i32 samples = 4;
        var covered = 0L;
        Parallel.For(0, height, () => 0L, (y, _, count) =>
        {
            var row = y * width;
            var below = (y + 1) % height * width;
            for (var x = 0; x < width; x++)
            {
                var right = x + 1 == width ? 0 : x + 1;
                var (a, b) = (Alpha(row + x), Alpha(row + right));
                var (c, d) = (Alpha(below + x), Alpha(below + right));
                if (Math.Min(Math.Min(a, b), Math.Min(c, d)) >= cutoff) count += samples * samples;
                else if (Math.Max(Math.Max(a, b), Math.Max(c, d)) >= cutoff)
                    for (var sy = 0; sy < samples; sy++)
                    {
                        var fy = (sy + 0.5f) / samples;
                        var (left, end) = (a + (c - a) * fy, b + (d - b) * fy);
                        for (var sx = 0; sx < samples; sx++)
                            if (left + (end - left) * ((sx + 0.5f) / samples) >= cutoff) count++;
                    }
            }

            return count;
        }, count => Interlocked.Add(ref covered, count));
        return covered / (f64)((i64)width * height * samples * samples);

        f32 Alpha(i32 index) => Math.Min(1, level[index].W * alphaScale);
    }

    /// <summary>Texels in the space mips are averaged in: see <see cref="TextureKind"/>.</summary>
    private static Vector4[] ToLinear(ReadOnlySpan<u8> rgba, i32 width, i32 height, TextureKind kind)
    {
        var texels = new Vector4[width * height];
        for (var i = 0; i < texels.Length; i++)
        {
            var source = rgba.Slice(i * 4, 4);
            var value = new Vector4(source[0], source[1], source[2], source[3]) / 255f;
            texels[i] = kind switch
            {
                TextureKind.Color => Premultiply(new Vector4(SrgbToLinear[source[0]], SrgbToLinear[source[1]],
                    SrgbToLinear[source[2]], value.W)),
                TextureKind.Normal => new Vector4(UnitNormal(new Vector3(value.X, value.Y, value.Z) * 2 - Vector3.One), 1),
                _ => value,
            };
        }

        return texels;

        static Vector4 Premultiply(Vector4 c) => new(c.X * c.W, c.Y * c.W, c.Z * c.W, c.W);
    }

    private static void ToBytes(Vector4[] texels, Span<u8> rgba, TextureKind kind, f32 alphaScale)
    {
        for (var i = 0; i < texels.Length; i++)
        {
            var value = texels[i];
            var destination = rgba.Slice(i * 4, 4);
            switch (kind)
            {
                case TextureKind.Color:
                    var alpha = value.W;
                    var color = alpha > 0 ? new Vector3(value.X, value.Y, value.Z) / alpha : Vector3.Zero;
                    destination[0] = LinearToSrgb(color.X);
                    destination[1] = LinearToSrgb(color.Y);
                    destination[2] = LinearToSrgb(color.Z);
                    destination[3] = Unorm8(alpha * alphaScale);
                    break;
                case TextureKind.Normal:
                    var normal = UnitNormal(new Vector3(value.X, value.Y, value.Z)) * 0.5f + new Vector3(0.5f);
                    destination[0] = Unorm8(normal.X);
                    destination[1] = Unorm8(normal.Y);
                    destination[2] = Unorm8(normal.Z);
                    destination[3] = 255;
                    break;
                default:
                    destination[0] = Unorm8(value.X);
                    destination[1] = Unorm8(value.Y);
                    destination[2] = Unorm8(value.Z);
                    destination[3] = Unorm8(value.W);
                    break;
            }
        }
    }

    /// <summary>Halves both sides with a 2x2 box filter; an odd last row or column is averaged with itself.</summary>
    private static (Vector4[] Texels, i32 Width, i32 Height) Downsample(Vector4[] source, i32 width, i32 height)
    {
        var (targetWidth, targetHeight) = (Math.Max(1, width / 2), Math.Max(1, height / 2));
        var target = new Vector4[targetWidth * targetHeight];
        Parallel.For(0, targetHeight, y =>
        {
            var y0 = Math.Min(y * 2, height - 1) * width;
            var y1 = Math.Min(y * 2 + 1, height - 1) * width;
            for (var x = 0; x < targetWidth; x++)
            {
                var x0 = Math.Min(x * 2, width - 1);
                var x1 = Math.Min(x * 2 + 1, width - 1);
                target[y * targetWidth + x] =
                    (source[y0 + x0] + source[y0 + x1] + source[y1 + x0] + source[y1 + x1]) * 0.25f;
            }
        });
        return (target, targetWidth, targetHeight);
    }

    /// <summary>Bilinear resize, used to round a texture's size.</summary>
    private static Vector4[] Resample(Vector4[] source, i32 width, i32 height, i32 targetWidth, i32 targetHeight)
    {
        var target = new Vector4[targetWidth * targetHeight];
        Parallel.For(0, targetHeight, y =>
        {
            var sy = Math.Clamp((y + 0.5f) * height / targetHeight - 0.5f, 0, height - 1);
            var (y0, fy) = ((i32)sy, sy - (i32)sy);
            var y1 = Math.Min(y0 + 1, height - 1);
            for (var x = 0; x < targetWidth; x++)
            {
                var sx = Math.Clamp((x + 0.5f) * width / targetWidth - 0.5f, 0, width - 1);
                var (x0, fx) = ((i32)sx, sx - (i32)sx);
                var x1 = Math.Min(x0 + 1, width - 1);
                var top = Vector4.Lerp(source[y0 * width + x0], source[y0 * width + x1], fx);
                var bottom = Vector4.Lerp(source[y1 * width + x0], source[y1 * width + x1], fx);
                target[y * targetWidth + x] = Vector4.Lerp(top, bottom, fy);
            }
        });
        return target;
    }

    private static Vector3 UnitNormal(Vector3 v) => v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : Vector3.UnitZ;

    private static u8 Unorm8(f32 value) => (u8)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f);

    private static readonly f32[] SrgbToLinear = Enumerable.Range(0, 256).Select(i =>
    {
        var c = i / 255f;
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }).ToArray();

    private static u8 LinearToSrgb(f32 linear)
    {
        linear = Math.Clamp(linear, 0f, 1f);
        var c = linear <= 0.0031308f ? linear * 12.92f : 1.055f * MathF.Pow(linear, 1 / 2.4f) - 0.055f;
        return Unorm8(c);
    }
}
