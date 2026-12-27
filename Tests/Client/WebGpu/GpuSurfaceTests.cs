using Engine.Client.WebGpu;
using Xunit;
using WebGpuSharp;
using Outcome = Engine.Client.WebGpu.GpuSurface.AcquireOutcome;

namespace Tests.Client.WebGpu;

public sealed class GpuSurfaceTests
{
    [Theory]
    [InlineData(SurfaceGetCurrentTextureStatus.SuccessOptimal, Outcome.Render)]
    [InlineData(SurfaceGetCurrentTextureStatus.SuccessSuboptimal, Outcome.RenderThenReconfigure)]
    [InlineData(SurfaceGetCurrentTextureStatus.Timeout, Outcome.Skip)]
    [InlineData(SurfaceGetCurrentTextureStatus.Outdated, Outcome.SkipAndReconfigure)]
    [InlineData(SurfaceGetCurrentTextureStatus.Lost, Outcome.SkipAndReconfigure)]
    [InlineData(SurfaceGetCurrentTextureStatus.Error, Outcome.Fail)]
    internal void Classify_MapsEveryStatus(SurfaceGetCurrentTextureStatus status, Outcome expected) =>
        Assert.Equal(expected, GpuSurface.Classify(status));

    private static readonly TextureFormat[] DesktopFormats =
        [TextureFormat.BGRA8Unorm, TextureFormat.RGBA8Unorm, TextureFormat.RGB10A2Unorm, TextureFormat.RGBA16Float];

    [Fact]
    public void ChooseFormat_TenBit_PrefersRgb10A2()
    {
        Assert.Equal(TextureFormat.RGB10A2Unorm, GpuSurface.ChooseFormat(DesktopFormats, SurfaceColorDepth.TenBit));
    }

    [Fact]
    public void ChooseFormat_TenBit_FallsBackToPreferred8BitWhenUnsupported()
    {
        TextureFormat[] canvasFormats = [TextureFormat.RGBA8Unorm, TextureFormat.BGRA8Unorm, TextureFormat.RGBA16Float];
        Assert.Equal(TextureFormat.RGBA8Unorm, GpuSurface.ChooseFormat(canvasFormats, SurfaceColorDepth.TenBit));
    }

    [Fact]
    public void ChooseFormat_EightBit_UsesFirstSupported8BitUnormFormat()
    {
        Assert.Equal(TextureFormat.BGRA8Unorm, GpuSurface.ChooseFormat(DesktopFormats, SurfaceColorDepth.EightBit));
        TextureFormat[] rgbaPreferred = [TextureFormat.RGBA8Unorm, TextureFormat.BGRA8Unorm];
        Assert.Equal(TextureFormat.RGBA8Unorm, GpuSurface.ChooseFormat(rgbaPreferred, SurfaceColorDepth.EightBit));
    }

    [Fact]
    public void ChooseFormat_FallsBackToRgba8UnormThenFirst()
    {
        Assert.Equal(TextureFormat.RGBA8Unorm,
            GpuSurface.ChooseFormat([TextureFormat.RGBA16Float, TextureFormat.RGBA8Unorm], SurfaceColorDepth.TenBit));
        Assert.Equal(TextureFormat.RGBA16Float,
            GpuSurface.ChooseFormat([TextureFormat.RGBA16Float], SurfaceColorDepth.TenBit));
    }

    [Fact]
    public void ChooseFormat_ThrowsWithoutFormats() =>
        Assert.Throws<GpuUnavailableException>(() => GpuSurface.ChooseFormat([], SurfaceColorDepth.TenBit));

    [Fact]
    public void ChoosePresentMode_UsesRequestedWhenSupportedElseFifo()
    {
        PresentMode[] supported = [PresentMode.Fifo, PresentMode.Mailbox];
        Assert.Equal(PresentMode.Mailbox, GpuSurface.ChoosePresentMode(supported, PresentMode.Mailbox));
        Assert.Equal(PresentMode.Fifo, GpuSurface.ChoosePresentMode(supported, PresentMode.Immediate));
    }
}
