using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Core.Config;
using Engine.Client.Core.Game;
using Engine.Client.Renderer;
using Engine.Client.WebGpu;
using Engine.Common.Core.Systems;
using Hexa.NET.ImGui;
using Hexa.NET.SDL3;

namespace Engine.Client.Desktop.Platform;

public class WindowingLayer(
    WindowConfig config,
    GpuContext gpu,
    LayerStack layerStack,
    IHostApplicationLifetime lifetime,
    ILogger<WindowingLayer> logger,
    MouseCapture? capture = null,
    DebugPanels? panels = null) : IRenderLayer
{
    public void Attach()
    {
        var flags = SDLWindowFlags.Transparent | SDLWindowFlags.Hidden | SDLWindowFlags.AllowHighdpi;

        if (config.FullscreenBorderless) flags |= SDLWindowFlags.Fullscreen;
        else if (config.Resizable) flags |= SDLWindowFlags.Resizable;

        if (config.VSync) flags |= SDLWindowFlags.SurfaceVsyncAdaptive;

        MainWindow = SDL.CreateWindow(config.Title ?? "Default", 10, 10, (u64)flags);
        _mainWindowId = SDL.GetWindowID(MainWindow);
        if (config is { X: { } x, Y: { } y })
            SDL.SetWindowPosition(MainWindow, x, y);
        if (config is { Width: { } w, Height: { } h })
            SDL.SetWindowSize(MainWindow, w, h);
        SDL.ShowWindow(MainWindow);
        ShowTitle();
    }

    public SDLWindowPtr MainWindow { get; set; }
    private uint _mainWindowId;

    /// <summary>Follows <see cref="WindowConfig.Title"/>, which a program may change while it runs.</summary>
    private string? _shownTitle;

    /// <summary>Whether SDL holds the mouse; follows <see cref="MouseCapture.Captured"/> once a frame.</summary>
    private bool _mouseHeld;

    private void ProcessEvent(SDLEvent sdlEvent)
    {
        //logger.LogInformation("SDL event {SdlEventType}", (SDLEventType)sdlEvent.Type);
        i32 x = 0, y = 0;
        var handled = false;
        switch ((SDLEventType)sdlEvent.Type)
        {
            case SDLEventType.WindowCloseRequested:
                var windowEvent = sdlEvent.Window;
                if (windowEvent.WindowID == _mainWindowId)
                {
                    RequestQuit();
                }

                break;
            case SDLEventType.Quit:
                RequestQuit();
                break;
            case SDLEventType.Terminating:
                lifetime.StopApplication();
                break;
            case SDLEventType.WindowShown:
                //TODO Load();
                break;
            case SDLEventType.MouseMotion:
                SDL.GetWindowPosition(SDL.GetWindowFromID(sdlEvent.Motion.WindowID), ref x, ref y);
                handled = layerStack.DispatchEvent(new AjivaMouseEvent
                {
                    Type = AjivaMouseEventType.Move,
                    X = sdlEvent.Motion.X + x,
                    Y = sdlEvent.Motion.Y + y,
                    DeltaX = sdlEvent.Motion.Xrel,
                    DeltaY = sdlEvent.Motion.Yrel,
                    Captured = _mouseHeld,
                });
                break;
            case SDLEventType.MouseButtonUp or SDLEventType.MouseButtonDown:
                SDL.GetWindowPosition(SDL.GetWindowFromID(sdlEvent.Motion.WindowID), ref x, ref y);
                var ajivaMouseEvent = new AjivaMouseEvent
                {
                    Type = sdlEvent.Button.Down == 0 ? AjivaMouseEventType.ButtonUp : AjivaMouseEventType.ButtonDown,
                    Button = sdlEvent.Button.Button switch
                    {
                        SDL.SDL_BUTTON_LEFT => AjivaMouseButton.Left,
                        SDL.SDL_BUTTON_RIGHT => AjivaMouseButton.Right,
                        SDL.SDL_BUTTON_MIDDLE => AjivaMouseButton.Middle,
                        SDL.SDL_BUTTON_X1 => AjivaMouseButton.Button4,
                        SDL.SDL_BUTTON_X2 => AjivaMouseButton.Button5,
                        var a and > SDL.SDL_BUTTON_X2 => (AjivaMouseButton)
                            (a - SDL.SDL_BUTTON_X2 + (i32)AjivaMouseButton.Button5 + 1),
                        _ => AjivaMouseButton.Left
                    },
                    X = sdlEvent.Button.X + x,
                    Y = sdlEvent.Button.Y + y,
                    Captured = _mouseHeld,
                };
                handled = layerStack.DispatchEvent(ajivaMouseEvent);
                break;
            case SDLEventType.MouseWheel:
                handled = layerStack.DispatchEvent(new AjivaMouseEvent
                {
                    Type = AjivaMouseEventType.Scroll,
                    DeltaX = sdlEvent.Wheel.X,
                    DeltaY = sdlEvent.Wheel.Y,
                    Captured = _mouseHeld,
                });
                break;
            case SDLEventType.WindowFocusLost:
                capture?.Captured = false;
                break;
            case SDLEventType.KeyDown when _mouseHeld && SdlInputMapper.ToAjivaKey(sdlEvent.Key.Scancode) == MouseCapture.ReleaseKey:
                capture?.Captured = false;
                break;
            case SDLEventType.KeyDown when panels is not null && SdlInputMapper.ToAjivaKey(sdlEvent.Key.Scancode) == DebugPanels.ToggleKey:
                if (sdlEvent.Key.Repeat == 0) panels.Shown = !panels.Shown;
                break;
            case SDLEventType.KeyDown:
                if (sdlEvent.Key.Repeat == 0)
                    handled = layerStack.DispatchEvent(new AjivaKeyboardEvent(
                        SdlInputMapper.ToAjivaKey(sdlEvent.Key.Scancode),
                        SdlInputMapper.ToAjivaModifiers((SDLKeymod)sdlEvent.Key.Mod),
                        AjivaKeyboardEventType.KeyDown));
                break;
            case SDLEventType.KeyUp:
                if (sdlEvent.Key.Repeat == 0)
                    handled = layerStack.DispatchEvent(new AjivaKeyboardEvent(
                        SdlInputMapper.ToAjivaKey(sdlEvent.Key.Scancode),
                        SdlInputMapper.ToAjivaModifiers((SDLKeymod)sdlEvent.Key.Mod),
                        AjivaKeyboardEventType.KeyUp));
                break;

            case SDLEventType.WindowMouseEnter or SDLEventType.WindowMouseLeave or SDLEventType.WindowFocusGained
                or SDLEventType.WindowMoved or SDLEventType.WindowPixelSizeChanged or SDLEventType.WindowSafeAreaChanged or SDLEventType.WindowResized or SDLEventType.WindowExposed
                or SDLEventType.KeyboardAdded or SDLEventType.KeyboardRemoved or SDLEventType.MouseAdded or SDLEventType.MouseRemoved
                or SDLEventType.ClipboardUpdate:
                break;

            default:
                logger.LogWarning("Unhandled SDL event {SdlEventType}", (SDLEventType)sdlEvent.Type);
                break;
        }

        if (!handled && !(_mouseHeld && IsNewInput((SDLEventType)sdlEvent.Type)))
            layerStack.DispatchEvent(sdlEvent);
    }

    /// <summary>What ImGui must not see while the mouse is captured. It still hears of keys and buttons that go up.</summary>
    private static bool IsNewInput(SDLEventType type) => type is SDLEventType.MouseMotion or SDLEventType.MouseButtonDown
        or SDLEventType.MouseWheel or SDLEventType.KeyDown or SDLEventType.TextInput;

    private void HoldMouse()
    {
        var hold = capture is { Captured: true };
        if (hold == _mouseHeld) return;
        _mouseHeld = hold;
        if (!SDL.SetWindowRelativeMouseMode(MainWindow, hold))
            logger.LogWarning("The mouse can't be {Change}: {Error}", hold ? "captured" : "released", SDL.GetErrorS());

        // ImGui would go on placing the pointer, and show it.
        var io = ImGui.GetIO();
        const ImGuiConfigFlags ignored = ImGuiConfigFlags.NoMouse | ImGuiConfigFlags.NoMouseCursorChange;
        io.ConfigFlags = hold ? io.ConfigFlags | ignored : io.ConfigFlags & ~ignored;
    }

    private void RequestQuit()
    {
        if (!layerStack.DispatchEvent(new AjivaQuitRequest())) lifetime.StopApplication();
    }

    public void Render(UpdateInfo info, RenderTarget target)
    {
        SDLEvent sdlEvent = default;

        SDL.PumpEvents();
        while (SDL.PollEvent(ref sdlEvent))
        {
            ProcessEvent(sdlEvent);
        }

        HoldMouse();
        ShowTitle();
    }

    private void ShowTitle()
    {
        if (_shownTitle == config.Title) return;
        _shownTitle = config.Title;
        SDL.SetWindowTitle(MainWindow, $"{_shownTitle} {gpu.AdapterInfo.BackendType} {gpu.AdapterInfo.Device}");
    }

    public void Update(UpdateInfo info)
    {
    }

    public void Detach() => SDL.DestroyWindow(MainWindow);

    private bool _enabled = true;
    public ref bool Enabled => ref _enabled;
}