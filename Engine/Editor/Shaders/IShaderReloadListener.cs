using Engine.Client.Renderer.Wgsl;

namespace Engine.Editor.Shaders;

/// <summary>
/// Told by the <see cref="ShaderReloadManager"/> when a changed shader file was swapped in. Optional; register one to
/// act on reloads.
/// </summary>
public interface IShaderReloadListener
{
    /// <summary>Called on the reload loop, which waits for it.</summary>
    /// <param name="shaders"><see cref="ShaderReloadManager.CurrentShaders"/> after the swap.</param>
    /// <param name="changedAt">The <see cref="System.Diagnostics.Stopwatch"/> timestamp at which the change was seen.</param>
    void OnShaderReloaded(IReadOnlyList<IWgslShader> shaders, i64 changedAt);
}
