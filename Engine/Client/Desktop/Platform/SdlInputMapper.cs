using Engine.Client.Renderer.ClientCommon;
using Hexa.NET.SDL3;

namespace Engine.Client.Desktop.Platform;

/// <summary>Maps SDL3 scancodes and modifier masks into platform-independent <see cref="AjivaKey"/> values.</summary>
internal static class SdlInputMapper
{
    public static AjivaKey ToAjivaKey(SDLScancode scancode) => scancode switch
    {
        >= SDLScancode.A and <= SDLScancode.Z => AjivaKey.A + (u16)(scancode - SDLScancode.A),
        >= SDLScancode.Scancode1 and <= SDLScancode.Scancode9 => AjivaKey.D1 + (u16)(scancode - SDLScancode.Scancode1),
        SDLScancode.Scancode0 => AjivaKey.D0,
        >= SDLScancode.F1 and <= SDLScancode.F12 => AjivaKey.F1 + (u16)(scancode - SDLScancode.F1),
        >= SDLScancode.Kp1 and <= SDLScancode.Kp9 => AjivaKey.Keypad1 + (u16)(scancode - SDLScancode.Kp1),
        SDLScancode.Kp0 => AjivaKey.Keypad0,
        SDLScancode.Return => AjivaKey.Enter,
        SDLScancode.Escape => AjivaKey.Escape,
        SDLScancode.Backspace => AjivaKey.Backspace,
        SDLScancode.Tab => AjivaKey.Tab,
        SDLScancode.Space => AjivaKey.Space,
        SDLScancode.Minus => AjivaKey.Minus,
        SDLScancode.Equals => AjivaKey.Equal,
        SDLScancode.Leftbracket => AjivaKey.LeftBracket,
        SDLScancode.Rightbracket => AjivaKey.RightBracket,
        SDLScancode.Backslash => AjivaKey.Backslash,
        SDLScancode.Semicolon => AjivaKey.Semicolon,
        SDLScancode.Apostrophe => AjivaKey.Apostrophe,
        SDLScancode.Grave => AjivaKey.Grave,
        SDLScancode.Comma => AjivaKey.Comma,
        SDLScancode.Period => AjivaKey.Period,
        SDLScancode.Slash => AjivaKey.Slash,
        SDLScancode.Capslock => AjivaKey.CapsLock,
        SDLScancode.Numlockclear => AjivaKey.NumLock,
        SDLScancode.Scrolllock => AjivaKey.ScrollLock,
        SDLScancode.Printscreen => AjivaKey.PrintScreen,
        SDLScancode.Pause => AjivaKey.Pause,
        SDLScancode.Insert => AjivaKey.Insert,
        SDLScancode.Home => AjivaKey.Home,
        SDLScancode.Pageup => AjivaKey.PageUp,
        SDLScancode.Delete => AjivaKey.Delete,
        SDLScancode.End => AjivaKey.End,
        SDLScancode.Pagedown => AjivaKey.PageDown,
        SDLScancode.Right => AjivaKey.Right,
        SDLScancode.Left => AjivaKey.Left,
        SDLScancode.Down => AjivaKey.Down,
        SDLScancode.Up => AjivaKey.Up,
        SDLScancode.KpDivide => AjivaKey.KeypadDivide,
        SDLScancode.KpMultiply => AjivaKey.KeypadMultiply,
        SDLScancode.KpMinus => AjivaKey.KeypadMinus,
        SDLScancode.KpPlus => AjivaKey.KeypadPlus,
        SDLScancode.KpEnter => AjivaKey.KeypadEnter,
        SDLScancode.KpPeriod => AjivaKey.KeypadDecimal,
        SDLScancode.Lctrl => AjivaKey.LeftControl,
        SDLScancode.Lshift => AjivaKey.LeftShift,
        SDLScancode.Lalt => AjivaKey.LeftAlt,
        SDLScancode.Lgui => AjivaKey.LeftSuper,
        SDLScancode.Rctrl => AjivaKey.RightControl,
        SDLScancode.Rshift => AjivaKey.RightShift,
        SDLScancode.Ralt => AjivaKey.RightAlt,
        SDLScancode.Rgui => AjivaKey.RightSuper,
        _ => AjivaKey.Unknown,
    };

    public static AjivaKeyModifiers ToAjivaModifiers(SDLKeymod mod)
    {
        var result = AjivaKeyModifiers.None;
        if ((mod & SDLKeymod.Lshift) != 0) result |= AjivaKeyModifiers.LeftShift;
        if ((mod & SDLKeymod.Rshift) != 0) result |= AjivaKeyModifiers.RightShift;
        if ((mod & SDLKeymod.Lctrl) != 0) result |= AjivaKeyModifiers.LeftControl;
        if ((mod & SDLKeymod.Rctrl) != 0) result |= AjivaKeyModifiers.RightControl;
        if ((mod & SDLKeymod.Lalt) != 0) result |= AjivaKeyModifiers.LeftAlt;
        if ((mod & SDLKeymod.Ralt) != 0) result |= AjivaKeyModifiers.RightAlt;
        if ((mod & SDLKeymod.Lgui) != 0) result |= AjivaKeyModifiers.LeftSuper;
        if ((mod & SDLKeymod.Rgui) != 0) result |= AjivaKeyModifiers.RightSuper;
        if ((mod & SDLKeymod.Num) != 0) result |= AjivaKeyModifiers.NumLock;
        if ((mod & SDLKeymod.Caps) != 0) result |= AjivaKeyModifiers.CapsLock;
        return result;
    }
}
