using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Assets;

namespace Engine.Editor.Assets;

internal static class ShaderDataExtensions
{
    extension(IWgslShader shader)
    {
        /// <summary>The shader as it is published: without its source map, which only the editor can use.</summary>
        public ShaderData ToData() => new(shader.GetType().Name, shader.InterfaceHash, shader.ShaderSource);
    }
}
