using Engine.Client.Renderer;
using System.Buffers.Binary;
using Engine.Client.Renderer.Pipelines;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class BlurChainTests
{
    private const uint Size = 256;

    // As bits, because GlmSharp has a System.Half of its own, which makes the name ambiguous.
    private const ushort HalfPoint4 = 0x3666, Half3 = 0x4200, Half1000 = 0x63D0;

    [Theory]
    [InlineData(1, 0.75f, 0f)]
    [InlineData(6, 0.75f, 1f)]
    [InlineData(BlurChain.MostLevels, 1f, 4f)]
    public async Task An_even_image_stays_as_it_is(int levels, float spread, float damping)
    {
        var blurred = await BlurAsync((_, _) => Half3, new BlurSettings(levels, spread, damping));

        Assert.All(blurred, value => Assert.Equal(3f, value, 0.01f));
    }

    [Fact]
    public async Task Threshold_suppresses_dark_pixels_and_keeps_bright_highlights()
    {
        var dark = await BlurAsync((_, _) => HalfPoint4, new BlurSettings(4, 0.75f, Threshold: 1f, Knee: 0.5f));
        var bright = await BlurAsync((_, _) => Half3, new BlurSettings(4, 0.75f, Threshold: 1f, Knee: 0.5f));

        Assert.All(dark, value => Assert.Equal(0f, value, 1e-4f));
        // 3.0 above threshold 1.0 (well past knee 0.5) contributes 3.0 - 1.0 = 2.0.
        Assert.All(bright, value => Assert.Equal(2f, value, 0.02f));
    }

    [Fact]
    public async Task Fractional_levels_blend_smoothly_between_integer_steps()
    {
        var level4 = await BlurAsync(Spot, new BlurSettings(4f, 1f));
        var level4Half = await BlurAsync(Spot, new BlurSettings(4.5f, 1f));
        var level5 = await BlurAsync(Spot, new BlurSettings(5f, 1f));

        Assert.True(level4.Max() > level4Half.Max(), $"Expected {level4.Max()} > {level4Half.Max()}");
        Assert.True(level4Half.Max() > level5.Max(), $"Expected {level4Half.Max()} > {level5.Max()}");
        Assert.Equal(1000f / 4, level4Half.Sum(), 2f);
    }

    [Fact]
    public void Effective_levels_scales_with_viewport_height()
    {
        var bloom = new Bloom(Levels: 6);

        Assert.Equal(6f, bloom.EffectiveLevels(720), 1e-4f);
        Assert.Equal(7f, bloom.EffectiveLevels(1440), 1e-4f);
        Assert.Equal(5f, bloom.EffectiveLevels(360), 1e-4f);
        Assert.InRange(bloom.EffectiveLevels(1080), 6.5f, 6.65f);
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
