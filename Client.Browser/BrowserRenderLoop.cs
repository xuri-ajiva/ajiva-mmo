using System.Runtime.InteropServices.JavaScript;
using Client.Renderer;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Renderers;
using Common.Systems;
using Client.WebGpu;
using WebGpuSharp;

namespace Client.Browser;

/// <summary>
/// Drives the deferred renderer from <c>requestAnimationFrame</c> and copies its output into the canvas. The browser
/// runs .NET on its main thread, so this loop is the only render thread and must never block: it yields to the page
/// between frames, which is also when the canvas presents.
/// </summary>
internal sealed class BrowserRenderLoop(
    GpuContextHost gpuHost,
    GpuOptions options,
    GpuRetireQueue retireQueue,
    Scene scene,
    ICamera camera,
    Instanced3dDeferredRenderer renderer,
    ILogger<BrowserRenderLoop> logger,
    ILogger<GpuSurface> surfaceLogger)
{
    /// <summary>Renders until the GPU device is lost. Returns with the renderer torn down.</summary>
    public async Task RunAsync(string canvasSelector)
    {
        var context = gpuHost.Context;
        using var canvas = PageInterop.GetCanvas(canvasSelector);
        using var surface = new GpuSurface(context, new SurfaceSource.HtmlCanvas(canvasSelector), options,
            surfaceLogger, "Canvas", TextureUsage.RenderAttachment | TextureUsage.CopyDst);

        scene.LoadProceduralLevel();
        renderer.Initiallize();
        try
        {
            logger.LogInformation("Rendering the scene to {Selector} as {Format}", canvasSelector, surface.Format);
            var startMs = await PageInterop.NextAnimationFrame();
            var lastMs = startMs;
            u64 frames = 0;
            while (!context.IsLost)
            {
                var nowMs = await PageInterop.NextAnimationFrame();
                var info = new UpdateInfo(++frames, (f32)((nowMs - lastMs) / 1000), (f32)((nowMs - startMs) / 1000));
                lastMs = nowMs;
                RenderFrame(info, context, surface, canvas);
                retireQueue.Flush();
            }

            logger.LogCritical("GPU device lost; stopped rendering");
        }
        finally
        {
            renderer.Teardown();
            scene.UnloadLevel();
            retireQueue.Flush();
        }
    }

    private void RenderFrame(UpdateInfo info, GpuContext context, GpuSurface surface, JSObject canvas)
    {
        camera.Update(info);
        renderer.Update(info);

        var width = (u32)PageInterop.PixelWidth(canvas);
        var height = (u32)PageInterop.PixelHeight(canvas);
        if (!surface.TryAcquireFrame(width, height, out var frame)) return;
        using (frame)
        {
            if (renderer.Render(info, new RenderTarget(context.Queue), frame.Width, frame.Height, false) is not
                { } color)
                return;

            if (color.Tex.GetFormat() != frame.Format)
                throw new GpuUnavailableException(
                    $"The scene renders {color.Tex.GetFormat()} but the canvas wants {frame.Format}; copying needs " +
                    "the same format, so this browser needs a blit pass.");

            using var commands = context.Device.CreateCommandEncoder(new CommandEncoderDescriptor
                { Label = "CopySceneToCanvas" });
            commands.CopyTextureToTexture(
                new TexelCopyTextureInfo { Texture = color.Tex },
                new TexelCopyTextureInfo { Texture = frame.Texture },
                new Extent3D(frame.Width, frame.Height, 1));
            commands.FinishAndSubmit(context.Queue);
            frame.Present();
        }
    }
}
