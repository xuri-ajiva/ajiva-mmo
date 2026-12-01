using JetBrains.Annotations;
using Silk.NET.WebGPU;
using Silk.NET.WebGPU.Safe;

// PROTOTYPE: Silk-side frame scopes for Client.Renderer until it is ported to WebGPUSharp (docs/webgpu-plan.md,
// step 5). The WebGPUSharp encoders are IDisposable themselves, so this folder is deleted then.
namespace Client.WebGpu.SilkBridge;

public static class SurfaceFrames
{
    extension(SurfacePtr surface)
    {
        /// <summary>Acquires the current frame and its view. Dispose the frame before acquiring another.</summary>
        public unsafe SurfaceFrame AcquireFrame(TextureFormat format, uint width, uint height,
            out SurfaceGetCurrentTextureStatus status, out bool suboptimal)
        {
            var (texture, needsReconfigure, acquisitionStatus) = surface.GetCurrentTexture();
            status = acquisitionStatus;
            suboptimal = needsReconfigure;
            if ((Texture*)texture == null) return default;

            if (status != SurfaceGetCurrentTextureStatus.Success)
            {
                texture.Release();
                return default;
            }

            try
            {
                var view = texture.CreateView(format, TextureViewDimension.Dimension2D, TextureAspect.All,
                    baseMipLevel: 0, mipLevelCount: 1, baseArrayLayer: 0, arrayLayerCount: 1, label: "SwapchainView");
                return new SurfaceFrame(surface, texture, view, width, height, format);
            }
            catch
            {
                texture.Release();
                throw;
            }
        }
    }

    extension(SurfaceFrame frame)
    {
        /// <summary>Presents a valid frame once its rendering commands have been submitted.</summary>
        public void Present() => frame.Surface.Present();
    }
}

/// <summary>Owns the acquired texture and its view. Keep the owner in a single frame scope.</summary>
[MustDisposeResource]
public readonly ref struct SurfaceFrame : IDisposable
{
    internal SurfaceFrame(SurfacePtr surface, TexturePtr texture, TextureViewPtr view,
        uint width, uint height, TextureFormat format)
    {
        Surface = surface;
        Texture = texture;
        View = view;
        Width = width;
        Height = height;
        Format = format;
    }

    internal SurfacePtr Surface { get; }
    public TexturePtr Texture { get; }
    public TextureViewPtr View { get; }
    public uint Width { get; }
    public uint Height { get; }
    public TextureFormat Format { get; }
    public unsafe bool IsValid => (Texture*)Texture != null;

    public void Dispose()
    {
        if (!IsValid) return;
        try
        {
            View.Release();
        }
        finally
        {
            Texture.Release();
        }
    }
}
