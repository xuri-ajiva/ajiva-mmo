using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Engine.Client.WebGpu;
using Engine.Interception;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Capture;

/// <summary>An 8-bit RGBA image, rows top to bottom without padding.</summary>
[ExcludeFromInterception]
public sealed record CapturedImage(u32 Width, u32 Height, u8[] Rgba)
{
    /// <summary>Writes the image as a PNG without filtering, which is enough for screenshots of a few MiB.</summary>
    public void SavePng(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var file = File.Create(path);
        file.Write([0x89, (u8)'P', (u8)'N', (u8)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<u8> header = stackalloc u8[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, Width);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], Height);
        header[8] = 8; // bits per channel
        header[9] = 6; // RGBA
        WriteChunk(file, "IHDR", header);

        using var pixels = new MemoryStream();
        using (var zlib = new ZLibStream(pixels, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = (i32)Width * 4;
            for (var y = 0; y < Height; y++)
            {
                zlib.WriteByte(0); // no filter
                zlib.Write(Rgba, y * row, row);
            }
        }

        WriteChunk(file, "IDAT", pixels.GetBuffer().AsSpan(0, (i32)pixels.Length));
        WriteChunk(file, "IEND", []);
    }

    private static void WriteChunk(Stream output, string type, ReadOnlySpan<u8> data)
    {
        Span<u8> head = stackalloc u8[8];
        BinaryPrimitives.WriteUInt32BigEndian(head, (u32)data.Length);
        for (var i = 0; i < 4; i++) head[4 + i] = (u8)type[i];
        output.Write(head);
        output.Write(data);
        var crc = Crc32.Update(Crc32.Update(0xFFFFFFFFu, head[4..]), data) ^ 0xFFFFFFFFu;
        Span<u8> tail = stackalloc u8[4];
        BinaryPrimitives.WriteUInt32BigEndian(tail, crc);
        output.Write(tail);
    }

    private static class Crc32
    {
        private static readonly u32[] Table = Build();

        private static u32[] Build()
        {
            var table = new u32[256];
            for (u32 n = 0; n < 256; n++)
            {
                var c = n;
                for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                table[n] = c;
            }

            return table;
        }

        public static u32 Update(u32 crc, ReadOnlySpan<u8> data)
        {
            foreach (var b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
            return crc;
        }
    }
}

/// <summary>Copies a rendered texture back to the CPU, for screenshots and image comparisons.</summary>
[ExcludeFromInterception]
public static class FrameCapture
{
    /// <summary>Copy rows must start at multiples of this many bytes.</summary>
    private const u32 RowAlignment = 256;

    /// <summary>
    /// Reads <paramref name="texture"/>, which must be <see cref="TextureFormat.BGRA8Unorm"/> or
    /// <see cref="TextureFormat.RGBA8Unorm"/> and have <see cref="TextureUsage.CopySrc"/>. Submits its own copy after
    /// whatever was submitted before, so call it after the frame that drew the texture.
    /// </summary>
    /// <exception cref="NotSupportedException">The texture has another format.</exception>
    /// <exception cref="InvalidOperationException">Mapping the read-back buffer failed.</exception>
    public static async Task<CapturedImage> ReadAsync(GpuContext gpu, Texture texture, u32 width, u32 height,
        CancellationToken token = default)
    {
        var format = texture.GetFormat();
        if (format is not (TextureFormat.BGRA8Unorm or TextureFormat.RGBA8Unorm))
            throw new NotSupportedException($"Capturing {format} textures isn't supported.");

        var rgba = await ReadRowsAsync(gpu, texture, width, height, 4, token);
        if (format == TextureFormat.BGRA8Unorm)
        {
            for (var i = 0; i < rgba.Length; i += 4) (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);
        }

        return new CapturedImage(width, height, rgba);
    }

    /// <summary>
    /// How many texels of an <see cref="TextureFormat.RGBA16Float"/> texture hold a value that is no number or infinite.
    /// The lit scene must have none: indirect light and reflections of the next frames would spread them.
    /// </summary>
    public static async Task<i32> CountBrokenAsync(GpuContext gpu, Texture texture, u32 width, u32 height,
        CancellationToken token = default)
    {
        if (texture.GetFormat() != TextureFormat.RGBA16Float)
            throw new NotSupportedException($"{texture.GetFormat()} textures can't be checked.");

        var rows = await ReadRowsAsync(gpu, texture, width, height, 8, token);
        var broken = 0;
        foreach (var texel in MemoryMarshal.Cast<u8, u64>(rows))
        {
            const u64 exponents = 0x7C00_7C00_7C00_7C00;
            // Adding 1 to the exponents that are all ones carries into the sign bits, which are cleared before.
            if (((texel & exponents) + 0x0400_0400_0400_0400 & 0x8000_8000_8000_8000) != 0) broken++;
        }

        return broken;
    }

    private static async Task<u8[]> ReadRowsAsync(GpuContext gpu, Texture texture, u32 width, u32 height, u32 texelBytes,
        CancellationToken token)
    {
        var stride = (width * texelBytes + RowAlignment - 1) / RowAlignment * RowAlignment;
        var size = (u64)stride * height;
        using Buffer staging = gpu.Device.CreateBuffer(new BufferDescriptor
        {
            Label = "FrameCapture",
            Usage = BufferUsage.MapRead | BufferUsage.CopyDst,
            Size = size,
        });

        using (var commands = gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor { Label = "FrameCapture" }))
        {
            commands.CopyTextureToBuffer(new TexelCopyTextureInfo { Texture = texture },
                new TexelCopyBufferInfo
                    { Buffer = staging, Layout = new TexelCopyBufferLayout { BytesPerRow = stride, RowsPerImage = height } },
                new Extent3D(width, height, 1));
            commands.FinishAndSubmit(gpu.Queue);
        }

        var status = await staging.MapAsync(MapMode.Read).WaitAsync(token);
        if (status != MapAsyncStatus.Success)
            throw new InvalidOperationException($"Mapping the capture buffer failed with {status}.");

        var rows = new u8[width * height * texelBytes];
        try
        {
            staging.GetConstMappedRange<u8>(0, (nuint)size, mapped =>
            {
                var row = (i32)(width * texelBytes);
                for (var y = 0; y < height; y++)
                    mapped.Slice((i32)(y * stride), row).CopyTo(rows.AsSpan(y * row, row));
            });
        }
        finally
        {
            staging.Unmap();
        }

        return rows;
    }
}
