using Engine.Editor.Assets;
using Engine.Client.Renderer.Wgsl;
using Microsoft.Extensions.Configuration;
using Engine.Server.Core.Assets.Cooking;

namespace Engine.Editor.Shaders;

/// <summary>Publishes the editor's shaders after every successful hot reload, while <see cref="Enabled"/>.</summary>
public sealed class ShaderReloadPublisher(ShaderPublisher publisher, IConfiguration configuration) : IShaderReloadListener
{
    // Set by the editor UI, read by the reload loop.
    private volatile bool _enabled = configuration.GetValue<bool>($"{nameof(ShaderReloadManager)}:PublishOnReload");

    /// <summary>Starts as <c>ShaderReloadManager:PublishOnReload</c> in the configuration.</summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public void OnShaderReloaded(IReadOnlyList<IWgslShader> shaders, i64 changedAt)
    {
        if (Enabled) _ = publisher.Publish([.. shaders.Select(shader => shader.ToData())], changedAt);
    }
}
