namespace Engine.Client.Renderer.ClientCommon;

public enum AjivaMouseEventType : u8
{
    DoubleClick,
    ButtonUp,
    ButtonDown,
    Move,
    Scroll
}

public enum AjivaMouseButton : u8
{
    Left = 0,
    Right = 1,
    Middle = 2,
    Button4 = 3,
    Button5 = 4,
}

/// <param name="Captured">
/// The mouse plays instead of pointing: its position means nothing, and moving it turns the view without a button.
/// </param>
public readonly record struct AjivaMouseEvent(
    AjivaMouseEventType Type,
    AjivaMouseButton Button,
    f32 X,
    f32 Y,
    f32 DeltaX,
    f32 DeltaY,
    bool Captured = false);

public enum AjivaKeyboardEventType : u8
{
    KeyDown,
    KeyUp,
}

/// <summary>
/// Platform-independent physical key codes (layout-independent, matching USB HID / SDL scancodes / DOM
/// <c>KeyboardEvent.code</c>). Letter, digit, function, and keypad ranges are contiguous.
/// </summary>
public enum AjivaKey : u16
{
    Unknown = 0,

    // Letters (contiguous: 1..26)
    A = 1, B, C, D, E, F, G, H, I, J, K, L, M,
    N, O, P, Q, R, S, T, U, V, W, X, Y, Z,

    // Top-row digits (D1..D9 contiguous, D0 follows)
    D1 = 30, D2, D3, D4, D5, D6, D7, D8, D9, D0,

    // Control / whitespace
    Enter = 40,
    Escape,
    Backspace,
    Tab,
    Space,

    // Punctuation
    Minus = 50,
    Equal,
    LeftBracket,
    RightBracket,
    Backslash,
    Semicolon,
    Apostrophe,
    Grave,
    Comma,
    Period,
    Slash,

    // Locks
    CapsLock = 70,
    NumLock,
    ScrollLock,

    // Function keys (contiguous: 80..91)
    F1 = 80, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,

    // Navigation
    PrintScreen = 100,
    Pause,
    Insert,
    Home,
    PageUp,
    Delete,
    End,
    PageDown,
    Right,
    Left,
    Down,
    Up,

    // Keypad (Keypad1..Keypad9 contiguous, Keypad0 follows)
    Keypad1 = 120, Keypad2, Keypad3, Keypad4, Keypad5, Keypad6, Keypad7, Keypad8, Keypad9, Keypad0,
    KeypadDivide = 130,
    KeypadMultiply,
    KeypadMinus,
    KeypadPlus,
    KeypadEnter,
    KeypadDecimal,

    // Modifiers
    LeftControl = 150,
    LeftShift,
    LeftAlt,
    LeftSuper,
    RightControl,
    RightShift,
    RightAlt,
    RightSuper,
}

[Flags]
public enum AjivaKeyModifiers : u16
{
    None = 0,
    LeftShift = 1 << 0,
    RightShift = 1 << 1,
    LeftControl = 1 << 2,
    RightControl = 1 << 3,
    LeftAlt = 1 << 4,
    RightAlt = 1 << 5,
    LeftSuper = 1 << 6,
    RightSuper = 1 << 7,
    NumLock = 1 << 8,
    CapsLock = 1 << 9,

    Shift = LeftShift | RightShift,
    Control = LeftControl | RightControl,
    Alt = LeftAlt | RightAlt,
    Super = LeftSuper | RightSuper,
}

public readonly record struct AjivaKeyboardEvent(
    AjivaKey KeyCode,
    AjivaKeyModifiers Modifiers,
    AjivaKeyboardEventType IsPressed);

/// <summary>The user wants to close the application. A layer that handles it keeps it open and closes it later itself.</summary>
public readonly record struct AjivaQuitRequest;

public ref struct AjivaEvent<T>(ref T eventData, bool handled)
{
    public readonly ref T EventData = ref eventData;
    public bool Handled = handled;
}

public interface IEventHandler<T>
{
    void OnEvent(ref AjivaEvent<T> inputEvent);
}
