namespace Engine.Client.Renderer.Wgsl;

/// <summary>Where the renderer takes its shaders from: a newer one may replace the last at any time.</summary>
public interface IShaderManager
{
    T GetCurrentShader<T>() where T : IWgslShader;
}
