using Engine.Client.Renderer.ClientCommon;

namespace Engine.Client.Browser;

/// <summary>
/// Drains queued DOM pointer, wheel, and keyboard events from <c>wwwroot/main.js</c> once per frame and dispatches
/// them through <see cref="LayerStack"/> as platform-independent <see cref="AjivaMouseEvent"/> and
/// <see cref="AjivaKeyboardEvent"/> values.
/// </summary>
internal sealed class BrowserInputBridge
{
    private const i32 MouseStride = 6;
    private const i32 KeyStride = 3;

    public void Drain(LayerStack layerStack)
    {
        var mouse = PageInterop.DrainMouseEvents();
        for (var i = 0; i + MouseStride <= mouse.Length; i += MouseStride)
        {
            layerStack.DispatchEvent(new AjivaMouseEvent(
                (AjivaMouseEventType)(u8)mouse[i],
                (AjivaMouseButton)(u8)mouse[i + 1],
                (f32)mouse[i + 2],
                (f32)mouse[i + 3],
                (f32)mouse[i + 4],
                (f32)mouse[i + 5]));
        }

        var keys = PageInterop.DrainKeyEvents();
        for (var i = 0; i + KeyStride <= keys.Length; i += KeyStride)
        {
            layerStack.DispatchEvent(new AjivaKeyboardEvent(
                (AjivaKey)(u16)keys[i],
                (AjivaKeyModifiers)(u16)keys[i + 1],
                (AjivaKeyboardEventType)(u8)keys[i + 2]));
        }
    }
}
