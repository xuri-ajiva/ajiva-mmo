using Engine.Client.Renderer.Pipelines;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class BlitPipelineTests
{
    [Fact]
    public async Task Blit_converts_BGRA8Unorm_to_RGBA8Unorm_preserving_exact_channels()
    {
        await using var gpu = await TestGpu.StartAsync();
        var device = gpu.Device;
        // BGRA8Unorm bytes for R=200, G=120, B=40, A=255 -> [B=40, G=120, R=200, A=255].
        byte[] bgraPixel = [40, 120, 200, 255];
        using var source = device.CreateTexture(new TextureDescriptor
        {
            Usage = TextureUsage.CopyDst | TextureUsage.TextureBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(1, 1, 1),
            Format = TextureFormat.BGRA8Unorm,
            MipLevelCount = 1,
            SampleCount = 1,
        });
        gpu.Queue.WriteTexture(new TexelCopyTextureInfo { Texture = source }, bgraPixel.AsSpan(),
            new TexelCopyBufferLayout { BytesPerRow = 4, RowsPerImage = 1 }, new Extent3D(1, 1, 1));

        using var target = device.CreateTexture(new TextureDescriptor
        {
            Usage = TextureUsage.RenderAttachment | TextureUsage.CopySrc,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(1, 1, 1),
            Format = TextureFormat.RGBA8Unorm,
            MipLevelCount = 1,
            SampleCount = 1,
        });
        using var sourceView = source.CreateView();
        using var targetView = target.CreateView();
        using var blit = new BlitPipeline(gpu.Loader, new CompiledShaderManager().GetCurrentShader<IBlitShader>(),
            TextureFormat.RGBA8Unorm);
        const uint rowBytes = 256;
        using var readback = device.CreateBuffer(new BufferDescriptor
            { Usage = BufferUsage.CopyDst | BufferUsage.CopySrc, Size = rowBytes });

        using (var commands = device.CreateCommandEncoder())
        {
            blit.Apply(commands, sourceView, targetView);
            commands.CopyTextureToBuffer(new TexelCopyTextureInfo { Texture = target },
                new TexelCopyBufferInfo { Buffer = readback, Layout = new() { BytesPerRow = rowBytes, RowsPerImage = 1 } },
                new Extent3D(1, 1, 1));
            commands.FinishAndSubmit(gpu.Queue);
        }

        var rgba = await gpu.ReadAsync<byte>(readback);
        Assert.Equal(200, rgba[0]);
        Assert.Equal(120, rgba[1]);
        Assert.Equal(40, rgba[2]);
        Assert.Equal(255, rgba[3]);
    }
}
