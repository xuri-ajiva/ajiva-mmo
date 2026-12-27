using Engine.Common.Core.Systems;
using WebGpuSharp;

namespace Engine.Client.Renderer;

public interface IRenderLayer : IAjivaLayer
{
    void Render(UpdateInfo info, RenderTarget target);
}

public readonly ref struct RenderTarget(Queue queue)
{
    public Queue Queue { get; } = queue;
}
