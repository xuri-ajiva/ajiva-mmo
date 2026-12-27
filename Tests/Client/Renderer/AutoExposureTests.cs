using Engine.Client.Renderer;
using Engine.Client.Renderer.Pipelines;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class AutoExposureTests
{
    private const float Manual = 1.6f, Grey = 0.18f;
    private const uint Size = 128;

    // With no time to adapt, so that a single frame shows the result.
    private static readonly AutoExposure AtOnce = new(Least: 1e-3f, Most: 1e3f, BrightenSeconds: 0, DarkenSeconds: 0);

    [Theory]
    [InlineData(0.01f)]
    [InlineData(0.18f)]
    [InlineData(5f)]
    public async Task At_full_strength_any_picture_becomes_middle_grey(float luminance)
    {
        var exposure = await AdjustAsync((_, _) => luminance, AtOnce with { Strength = 1 });

        Assert.Equal(Grey, exposure * luminance, 0.1f * Grey); // A bin is a tenth wide.
    }

    [Fact]
    public async Task Without_strength_only_the_compensation_counts()
    {
        var exposure = await AdjustAsync((_, _) => 0.01f, AtOnce with { Strength = 0, Compensation = 1 });

        Assert.Equal(Manual * 2, exposure, 0.01f);
    }

    [Fact]
    public async Task Black_and_a_bright_lamp_do_not_count()
    {
        // Half the picture is a black sky, a twentieth a lamp.
        var exposure = await AdjustAsync((x, y) => y < Size / 2 ? 0 : x < Size / 10 ? 1000 : 0.1f, AtOnce with { Strength = 1 });

        Assert.Equal(Grey, exposure * 0.1f, 0.1f * Grey);
    }

    [Fact]
    public async Task It_stays_within_its_limits_and_keeps_its_value_in_the_dark()
    {
        Assert.Equal(4, await AdjustAsync((_, _) => 1e-3f, AtOnce with { Strength = 1, Most = 4 }), 0.01f);
        Assert.Equal(0.5f, await AdjustAsync((_, _) => 1e3f, AtOnce with { Strength = 1, Least = 0.5f }), 0.01f);
        Assert.Equal(Manual, await AdjustAsync((_, _) => 0, AtOnce with { Strength = 1 }), 0.01f);
    }

    [Fact]
    public async Task It_takes_its_time_and_longer_into_the_dark()
    {
        var slow = new AutoExposure(Strength: 1, Least: 1e-3f, Most: 1e3f, BrightenSeconds: 2, DarkenSeconds: 1);

        var dark = await AdjustAsync((_, _) => Grey / Manual / 16, slow, seconds: 1);
        var bright = await AdjustAsync((_, _) => Grey / Manual * 16, slow, seconds: 1);

        // Four stops to go each way.
        Assert.Equal(4 * (1 - MathF.Exp(-0.5f)), MathF.Log2(dark / Manual), 0.1f);
        Assert.Equal(-4 * (1 - MathF.Exp(-1f)), MathF.Log2(bright / Manual), 0.1f);
    }

    /// <summary>The exposure after ten frames of a picture that start with <see cref="Manual"/>.</summary>
    private static async Task<float> AdjustAsync(Func<uint, uint, float> luminance, AutoExposure settings, float seconds = 0)
    {
        const int frames = 10;
        await using var gpu = await TestGpu.StartAsync();
        using var pipeline = new ExposurePipeline(gpu.Loader, ExposureShaders.From(new CompiledShaderManager()));
        using var scene = gpu.Device.CreateTexture(new TextureDescriptor
        {
            Usage = TextureUsage.CopyDst | TextureUsage.TextureBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(Size, Size, 1),
            Format = TextureFormat.RGBA32Float,
            MipLevelCount = 1,
            SampleCount = 1,
        });
        using var view = scene.CreateView();
        var exposure = Manual;
        for (var frame = 0; frame < frames; frame++)
        {
            // As the merge pass does: the picture has the current exposure in it.
            var pixels = new float[Size * Size * 4];
            for (uint y = 0; y < Size; y++)
            for (uint x = 0; x < Size; x++)
            {
                var pixel = pixels.AsSpan((int)((y * Size + x) * 4), 4);
                pixel[..3].Fill(luminance(x, y) * exposure);
                pixel[3] = 1;
            }

            gpu.Queue.WriteTexture(new TexelCopyTextureInfo { Texture = scene }, pixels,
                new TexelCopyBufferLayout { BytesPerRow = Size * 16, RowsPerImage = Size }, new Extent3D(Size, Size, 1));
            pipeline.Prepare(gpu.Queue, settings, Manual);
            using (var commands = gpu.Device.CreateCommandEncoder())
            {
                pipeline.Adjust(commands, gpu.Queue, view, Size, Size, settings, Manual, seconds / frames, null);
                commands.FinishAndSubmit(gpu.Queue);
            }

            exposure = (await gpu.ReadAsync<float>(pipeline.State))[0];
        }

        return exposure;
    }
}
