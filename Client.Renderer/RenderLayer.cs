using Common.Systems;
using WebGpuSharp;

namespace Client.Renderer;

public interface IRenderLayer : IAjivaLayer
{
    void Render(UpdateInfo info, RenderTarget target);
}

public readonly ref struct RenderTarget(Queue queue)
{
    public Queue Queue { get; } = queue;
}
