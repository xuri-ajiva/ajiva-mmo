using Engine.Client.Renderer.Resources;
using WebGpuSharp;

namespace Engine.Client.Renderer.VirtualFramebuffers
{
    public class RenderTexture
    {
        private readonly VirtualFramebuffer _framebuffer;

        public u32 Width => _framebuffer.Width;
        public u32 Height => _framebuffer.Height;

        public TextureFormat ColorFormat => _framebuffer.GetFormat(0);

        private RenderTexture(VirtualFramebuffer framebuffer)
        {
            _framebuffer = framebuffer;
        }

        public static RenderTexture Create(ResourceManager loader,
            TextureFormat colorFormat, u32 width = 0, u32 height = 0, string? label = null)
        {
            var framebuffer = new VirtualFramebuffer(loader, [
                ("Color", colorFormat)
            ], null, width, height, label: label);

            var renderTexture = new RenderTexture(framebuffer);

            renderTexture.EnsureSize(width, height);

            return renderTexture;
        }

        public bool TryGetTargets(out VirtualFramebuffer.ColorTargetView color)
        {
            var result = true;

            result &= _framebuffer.TryGetColorTarget(0, out color);

            return result;
        }

        public void EnsureSize(u32 width, u32 height)
        {
            _framebuffer.EnsureSize(width, height);
        }

        public void Release()
        {
            _framebuffer.Dispose();
        }
    }
}
