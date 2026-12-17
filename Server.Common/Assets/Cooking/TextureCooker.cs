using System.Numerics;
using Common.Assets;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Server.Common.Assets.Cooking;

/// <summary>What a texture holds; decides its format and how its mips are filtered.</summary>
public enum TextureKind : u8
{
    /// <summary>sRGB colour with alpha (BC7 sRGB). Mips are averaged in linear light with premultiplied alpha.</summary>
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
public sealed record TextureCookOptions(i32 Bc7UberLevel = 1, bool Mips = true)
{
    public static TextureCookOptions Default { get; } = new();
}

/// <summary>
/// Turns RGBA8 images into texture blobs (<see cref="TextureBlobHeader"/>): sizes rounded up to multiples of 4,
/// a full mip chain, every level block compressed.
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

    /// <summary>Decodes an image file into RGBA8 rows, top to bottom.</summary>
    public static (u8[] Rgba, i32 Width, i32 Height) Decode(string path)
    {
        Image<Rgba32> image;
        try
        {
            image = Image.Load<Rgba32>(path);
        }
        catch (NotSupportedException) when (Path.GetExtension(path).ToLowerInvariant() is ".tif" or ".tiff")
        {
            return UncompressedTiff.Read(File.ReadAllBytes(path));
        }

        using var _ = image;
        var rgba = new u8[image.Width * image.Height * 4];
        image.CopyPixelDataTo(rgba);
        return (rgba, image.Width, image.Height);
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

    public static u8[] CookFile(string path, TextureKind kind, TextureCookOptions? options = null)
    {
        var (rgba, width, height) = Decode(path);
        return Cook(rgba, width, height, kind, options);
    }

    /// <param name="rgba">width * height RGBA8 texels, rows top to bottom.</param>
    public static u8[] Cook(ReadOnlySpan<u8> rgba, i32 width, i32 height, TextureKind kind,
        TextureCookOptions? options = null)
    {
        options ??= TextureCookOptions.Default;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (rgba.Length != width * height * 4)
            throw new ArgumentException($"Expected {width * height * 4} bytes for {width}x{height} RGBA8.", nameof(rgba));

        var level = ToLinear(rgba, width, height, kind);
        var (cookedWidth, cookedHeight) = ((width + 3) & ~3, (height + 3) & ~3);
        if ((cookedWidth, cookedHeight) != (width, height))
            level = Resample(level, width, height, cookedWidth, cookedHeight);

        var header = new TextureBlobHeader(FormatOf(kind), (u32)cookedWidth, (u32)cookedHeight,
            options.Mips ? TextureBlobHeader.FullMipCount((u32)cookedWidth, (u32)cookedHeight) : 1);
        var blob = new u8[header.BlobBytes];
        header.Write(blob);

        var (levelWidth, levelHeight) = (cookedWidth, cookedHeight);
        var texels = new u8[levelWidth * levelHeight * 4];
        for (u32 mip = 0; mip < header.MipCount; mip++)
        {
            var bytes = texels.AsSpan(0, levelWidth * levelHeight * 4);
            ToBytes(level, bytes, kind);
            BcEncoder.Encode(header.Format, bytes, levelWidth, levelHeight,
                blob.AsSpan((i32)header.MipOffset(mip), (i32)header.MipBytes(mip)), options.Bc7UberLevel);

            if (mip + 1 < header.MipCount)
                (level, levelWidth, levelHeight) = Downsample(level, levelWidth, levelHeight);
        }

        return blob;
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

    private static void ToBytes(Vector4[] texels, Span<u8> rgba, TextureKind kind)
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
                    destination[3] = Unorm8(alpha);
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

    /// <summary>Bilinear resize, used to round a texture's size up to a multiple of 4.</summary>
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
