namespace Engine.Client.Renderer.Instancing;

/// <summary>
/// Draws entities. Called on the render thread every frame; the source owns its draws, keeps their instances current
/// and disposes them.
/// </summary>
public interface IEntityDrawSource
{
    /// <summary>Adds this frame's draws to <paramref name="draws"/>.</summary>
    void CollectDraws(EntityDraws draws);
}
