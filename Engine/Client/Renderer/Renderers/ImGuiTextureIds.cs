using Hexa.NET.ImGui;
using WebGpuSharp;
using WebGpuSharp.FFI;
using WebGpuSharp.Marshalling;

namespace Engine.Client.Renderer.Renderers;

/// <summary>
/// ImGui identifies textures by an opaque 64-bit id. Ours is the native address of a <see cref="TextureView"/>, so
/// any view can be shown with <c>ImGui.Image(view.ImGuiId)</c> without registering it first. The ImGui renderer turns
/// an id it does not own back into a retained view (<see cref="RetainView"/>) for as long as it caches a bind group for
/// it.
/// </summary>
public static class ImGuiTextureIds
{
    extension(TextureView view)
    {
        /// <summary>The id to pass to ImGui. Valid while the view is alive, which callers ensure for the frame.</summary>
        public ImTextureID ImGuiId => (nint)(nuint)WebGPUMarshal.GetHandle(view);
    }

    /// <summary>
    /// Takes a new reference on the view behind <paramref name="id"/>. The caller owns the returned wrapper and must
    /// dispose it. The id must come from <c>ImGuiId</c> of a view that is still alive this frame.
    /// </summary>
    internal static TextureView RetainView(ImTextureID id)
    {
        var handle = new TextureViewHandle((nuint)(nint)id.Handle);
        if (TextureViewHandle.IsNull(handle))
            throw new ArgumentException("ImGui texture id 0 names no texture view.", nameof(id));
        TextureViewHandle.Reference(handle);
        return WebGPUMarshal.ToSafeHandle<TextureView, TextureViewHandle>(handle)!;
    }
}
