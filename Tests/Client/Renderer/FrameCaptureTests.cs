using System.Buffers.Binary;
using System.IO.Compression;
using Engine.Client.Renderer.Capture;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class FrameCaptureTests
{
    /// <summary>70 pixels are 280 bytes a row, so the copy pads rows to 512 and the capture must drop the padding.</summary>
    [Fact]
    public async Task A_BGRA_texture_comes_back_as_RGBA_rows_and_as_a_PNG()
    {
        const uint width = 70, height = 3;
        var cancellationToken = TestContext.Current.CancellationToken;
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddLogging();
        builder.Services.AddMetrics();
        builder.Services.AddWebGpu(builder.Configuration, DawnFeatures.ForMultiThreadedDevice);
        builder.Services.AddSingleton<ResourceManager>();
        using var host = builder.Build();
        var gpuHost = host.Services.GetRequiredService<GpuContextHost>();
        try
        {
            await gpuHost.StartingAsync(cancellationToken);
        }
        catch (GpuUnavailableException exception)
        {
            Assert.Skip($"No compatible Dawn adapter: {exception.Message}");
            return;
        }

        var loader = host.Services.GetRequiredService<ResourceManager>();
        try
        {
            // Pixel (x, y) is B = x, G = y, R = 200, A = 255.
            var bgra = new byte[width * height * 4];
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                bgra.AsSpan((int)((y * width + x) * 4), 4).SetBytes([(byte)x, (byte)y, 200, 255]);
            var texture = loader.CreateTexture(TextureUsage.CopySrc, "capture test", 1, new Extent3D(width, height, 1),
                TextureFormat.BGRA8Unorm, TextureAspect.All);
            texture.WriteTexture(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bgra), new Extent3D(width, height, 1));

            var image = await FrameCapture.ReadAsync(loader.Gpu, texture.Texture, width, height, cancellationToken);

            Assert.Equal([200, 2, 69, 255], image.Rgba.AsSpan((int)((2 * width + 69) * 4), 4).ToArray());
            Assert.Equal([200, 0, 0, 255], image.Rgba.AsSpan(0, 4).ToArray());

            var path = Path.Combine(Path.GetTempPath(), $"capture-{Guid.NewGuid():N}.png");
            try
            {
                image.SavePng(path);
                Assert.Equal(image.Rgba, ReadPng(path, width, height));
            }
            finally
            {
                File.Delete(path);
            }
        }
        finally
        {
            host.Services.GetRequiredService<GpuRetireQueue>().Flush();
            await gpuHost.StoppedAsync(CancellationToken.None);
        }
    }

    /// <summary>Reads back what <see cref="CapturedImage.SavePng"/> writes: one IDAT of unfiltered rows.</summary>
    private static byte[] ReadPng(string path, uint width, uint height)
    {
        var file = File.ReadAllBytes(path).AsSpan();
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A], file[..8].ToArray());
        var at = 8;
        byte[]? compressed = null;
        while (at < file.Length)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(file[at..]);
            var type = System.Text.Encoding.ASCII.GetString(file.Slice(at + 4, 4));
            var data = file.Slice(at + 8, length);
            if (type == "IHDR")
            {
                Assert.Equal(width, BinaryPrimitives.ReadUInt32BigEndian(data));
                Assert.Equal(height, BinaryPrimitives.ReadUInt32BigEndian(data[4..]));
            }

            if (type == "IDAT") compressed = data.ToArray();
            at += 12 + length;
        }

        Assert.NotNull(compressed);
        using var zlib = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress);
        using var rows = new MemoryStream();
        zlib.CopyTo(rows);
        var raw = rows.ToArray();
        var row = (int)width * 4;
        Assert.Equal((row + 1) * (int)height, raw.Length);
        var rgba = new byte[row * height];
        for (var y = 0; y < height; y++)
        {
            Assert.Equal(0, raw[y * (row + 1)]);
            raw.AsSpan(y * (row + 1) + 1, row).CopyTo(rgba.AsSpan(y * row));
        }

        return rgba;
    }
}

file static class SpanExtensions
{
    public static void SetBytes(this Span<byte> target, ReadOnlySpan<byte> values) => values.CopyTo(target);
}
