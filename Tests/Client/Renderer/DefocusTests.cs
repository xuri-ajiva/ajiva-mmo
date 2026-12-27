using Engine.Client.Renderer;
using System.Buffers.Binary;
using System.Numerics;
using Engine.Client.Renderer.Pipelines;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class DefocusTests
{
    private const uint Size = 256;

    // Reverse Z without a far plane: the depth is 0.1 / distance.
    private static readonly Matrix4x4 Projection = new() { M11 = 1, M22 = 1, M34 = -1, M43 = 0.1f };

    [Fact]
    public void Discs_grow_away_from_the_focus_until_they_are_the_widest()
    {
        var lens = new DepthOfField(Aperture: 0.14f, MostBlur: 0.05f);

        Assert.Equal(0f, lens.DiscOf(2.5f, 2.5f));
        Assert.Equal(0.028f, lens.DiscOf(5f, 2.5f), 1e-5f);
        Assert.Equal(-0.05f, lens.DiscOf(0.5f, 2.5f));
        Assert.Equal(0.05f, lens.DiscOf(1e6f, 2.5f));
    }

    [Theory]
    [InlineData(DefocusBlur.Soft)]
    [InlineData(DefocusBlur.Discs)]
    [InlineData(DefocusBlur.Bokeh)]
    public async Task What_is_in_focus_stays_as_it_is(DefocusBlur blur)
    {
        var picture = await ApplyAsync(new DepthOfField(true, FocusDistance: 2, Blur: blur), 2);

        Assert.Equal(1000f, picture[(Size / 2 * Size) + Size / 2], 1f);
        Assert.Equal(0f, picture[(Size / 2 * Size) + Size / 2 + 6], 0.01f);
    }

    [Theory]
    [InlineData(DefocusBlur.Discs, 0.25f)]
    [InlineData(DefocusBlur.Bokeh, 0.1f)]
    public async Task A_lamp_far_away_becomes_a_disc_of_the_same_light(DefocusBlur blur, float tolerance)
    {
        var lens = new DepthOfField(true, Aperture: 0.16f, FocusDistance: 2, MostBlur: 0.2f, Blur: blur);
        var picture = await ApplyAsync(lens, 1000);

        Assert.Equal(4000f, picture.Sum(), 4000f * tolerance);
        var radius = lens.DiscOf(1000, 2) * Size / 2;
        var outside = picture.Where((_, pixel) =>
            Vector2.Distance(new Vector2(pixel % Size, pixel / Size), new Vector2(Size / 2f + 0.5f)) > radius + 4).Sum();
        Assert.True(outside < picture.Sum() * 0.03f, $"{outside} of the light is outside of the disc of {radius} pixels.");
    }

    /// <summary>The red of a black picture with four pixels of light in its middle, everything as far away as that.</summary>
    private static async Task<float[]> ApplyAsync(DepthOfField lens, float distance)
    {
        await using var gpu = await TestGpu.StartAsync();
        var pixels = new Half4[Size * Size];
        foreach (var at in (uint[])[Size / 2 * Size + Size / 2, Size / 2 * Size + Size / 2 + 1, (Size / 2 + 1) * Size + Size / 2, (Size / 2 + 1) * Size + Size / 2 + 1])
            pixels[at] = new Half4(0x63D0, 0x63D0, 0x63D0, 0x3C00); // 1000
        using var scene = gpu.Device.CreateTexture(Describe(TextureFormat.RGBA16Float, TextureUsage.CopyDst | TextureUsage.TextureBinding));
        gpu.Queue.WriteTexture(new TexelCopyTextureInfo { Texture = scene }, pixels.AsSpan(),
            new TexelCopyBufferLayout { BytesPerRow = Size * 8, RowsPerImage = Size }, new Extent3D(Size, Size, 1));

        using var depth = gpu.Device.CreateTexture(Describe(TextureFormat.Depth32Float, TextureUsage.RenderAttachment | TextureUsage.TextureBinding));
        using var pipeline = new DefocusPipeline(gpu.Loader, DefocusShaders.From(new CompiledShaderManager()));
        using var copy = gpu.Device.CreateBuffer(new BufferDescriptor { Size = Size * Size * 8, Usage = BufferUsage.CopyDst | BufferUsage.CopySrc });
        using var sceneView = scene.CreateView();
        using var depthView = depth.CreateView();
        using (var commands = gpu.Device.CreateCommandEncoder())
        {
            using (commands.BeginRenderPass(new RenderPassDescriptor
                   {
                       ColorAttachments = [],
                       DepthStencilAttachment = new RenderPassDepthStencilAttachment
                       {
                           View = depthView, DepthLoadOp = LoadOp.Clear, DepthStoreOp = StoreOp.Store, DepthClearValue = 0.1f / distance,
                       },
                   }))
            {
            }

            pipeline.Apply(commands, gpu.Queue, lens, Projection, sceneView, depthView, Size, Size, 1 / 60f, null);
            commands.CopyTextureToBuffer(new TexelCopyTextureInfo { Texture = pipeline.Texture },
                new TexelCopyBufferInfo { Buffer = copy, Layout = new TexelCopyBufferLayout { BytesPerRow = Size * 8, RowsPerImage = Size } },
                new Extent3D(Size, Size, 1));
            commands.FinishAndSubmit(gpu.Queue);
        }

        var result = await gpu.ReadAsync<byte>(copy);
        return [.. result.Chunk(8).Select(pixel => (float)BinaryPrimitives.ReadHalfLittleEndian(pixel))];
    }

    private static TextureDescriptor Describe(TextureFormat format, TextureUsage usage) => new()
    {
        Usage = usage, Dimension = TextureDimension.D2, Size = new Extent3D(Size, Size, 1), Format = format, MipLevelCount = 1, SampleCount = 1,
    };

    private readonly record struct Half4(ushort R, ushort G, ushort B, ushort A);
}
