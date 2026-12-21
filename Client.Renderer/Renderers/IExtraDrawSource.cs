using Client.Renderer.PbrRenderer;

namespace Client.Renderer.Renderers;

/// <summary>
/// Moving things drawn each frame that aren't entities with a <c>Renderable</c>, such as the pieces of destructibles.
/// Called on the render thread every frame; the source owns its draws, keeps their instances current and disposes them.
/// </summary>
public interface IExtraDrawSource
{
    /// <summary>Adds this frame's draws to <paramref name="draws"/>.</summary>
    void CollectDraws(List<PbrInstancedMeshBuffer> draws);
}
