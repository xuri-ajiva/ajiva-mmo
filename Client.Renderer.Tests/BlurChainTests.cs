using System.Buffers.Binary;
using Client.Renderer.Pipelines;
using Client.WebGpu;
using Client.Wgsl;
using WebGpuSharp;
using Xunit;

namespace Client.Renderer.Tests;

public sealed class BlurChainTests
{
    private const uint Size = 256;

    // As bits, because GlmSharp has a System.Half of its own, which makes the name ambiguous.
    private const ushort Half3 = 0x4200, Half1000 = 0x63D0;

    [Theory]
    [InlineData(1, 0.75f, 0f)]
    [InlineData(6, 0.75f, 1f)]
    [InlineData(BlurChain.MostLevels, 1f, 4f)]
    public async Task An_even_image_stays_as_it_is(int levels, float spread, float damping)
    {
        var blurred = await BlurAsync((_, _) => Half3, new BlurSettings(levels, spread, damping));

        Assert.All(blurred, value => Assert.Equal(3f, value, 0.01f));
    }

    [Theory]
    [InlineData(2, 0.5f)]
    [InlineData(4, 0.75f)]
    [InlineData(4, 1f)]
    public async Task Without_damping_no_light_is_lost(int levels, float spread)
    {
        var blurred = await BlurAsync(Spot, new BlurSettings(levels, spread));

        Assert.Equal(1000f / 4, blurred.Sum(), 2f); // A quarter as many pixels, each the average of four.
    }

    [Fact]
    public async Task More_spread_and_more_levels_make_it_wider()
    {
        var narrow = await BlurAsync(Spot, new BlurSettings(4, 0.5f));
        var spread = await BlurAsync(Spot, new BlurSettings(4, 1f));
        var deeper = await BlurAsync(Spot, new BlurSettings(5, 1f));

        Assert.True(narrow.Max() > spread.Max() * 2, $"{narrow.Max()} and {spread.Max()}");
        Assert.True(spread.Max() > deeper.Max() * 2, $"{spread.Max()} and {deeper.Max()}");
    }

    /// <summary>Why bloom has a damping at all: a tiny bright spot lights up far less than its brightness would.</summary>
    [Fact]
    public async Task Damping_dims_a_single_bright_pixel()
    {
        var damped = await BlurAsync(Spot, new BlurSettings(4, 0.75f, 1f));

        Assert.InRange(damped.Sum(), 0f, 1000f / 4 / 50);
    }

    private static ushort Spot(uint x, uint y) => (x, y) == (130, 125) ? Half1000 : (ushort)0;

    /// <summary>The red channel of the result, at half the size.</summary>
    private static async Task<float[]> BlurAsync(Func<uint, uint, ushort> image, BlurSettings settings)
    {
        await using var gpu = await TestGpu.StartAsync();
        var pixels = new ushort[Size * Size * 4];
        for (uint y = 0; y < Size; y++)
        for (uint x = 0; x < Size; x++)
            pixels.AsSpan((int)((y * Size + x) * 4), 4).Fill(image(x, y));

        using var source = gpu.Device.CreateTexture(new TextureDescriptor
        {
            Usage = TextureUsage.CopyDst | TextureUsage.TextureBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(Size, Size, 1),
            Format = TextureFormat.RGBA16Float,
            MipLevelCount = 1,
            SampleCount = 1,
        });
        gpu.Queue.WriteTexture(new TexelCopyTextureInfo { Texture = source }, pixels,
            new TexelCopyBufferLayout { BytesPerRow = Size * 8, RowsPerImage = Size }, new Extent3D(Size, Size, 1));

        const uint half = Size / 2;
        using var chain = new BlurChain(gpu.Loader, BlurShaders.From(new CompiledShaderManager()), "Test", readable: true);
        using var copy = gpu.Device.CreateBuffer(new BufferDescriptor
            { Size = half * half * 8, Usage = BufferUsage.CopyDst | BufferUsage.CopySrc });
        using (var view = source.CreateView())
        using (var commands = gpu.Device.CreateCommandEncoder())
        {
            chain.Apply(commands, gpu.Queue, view, Size, Size, settings, null, "");
            commands.CopyTextureToBuffer(new TexelCopyTextureInfo { Texture = chain.Texture },
                new TexelCopyBufferInfo
                {
                    Buffer = copy, Layout = new TexelCopyBufferLayout { BytesPerRow = half * 8, RowsPerImage = half },
                }, new Extent3D(half, half, 1));
            commands.FinishAndSubmit(gpu.Queue);
        }

        var result = await gpu.ReadAsync<byte>(copy);
        return [.. result.Chunk(8).Select(pixel => (float)BinaryPrimitives.ReadHalfLittleEndian(pixel))];
    }
}
