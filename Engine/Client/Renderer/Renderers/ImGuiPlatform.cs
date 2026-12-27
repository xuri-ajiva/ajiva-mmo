using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core;
using Engine.Common.Core.Systems;
using Hexa.NET.ImGui;
using Hexa.NET.SDL3;
using Silk.NET.Maths;
using WebGpuSharp;
using ImGuiImplSDL3 = Hexa.NET.ImGui.Backends.SDL3.ImGuiImplSDL3;

namespace Engine.Client.Renderer.Renderers;

public partial class ImGuiPlatform(
    ResourceManager loader,
    ILogger<ImGuiPlatform> logger,
    IShaderManager shaderManager,
    ISurfaceManager surfaceManager)
    : IEventHandler<SDLEvent>
{
    private static readonly Memory<u8> PlatformName = new("Ajiva ImGui Renderer\0"u8.ToArray());
    private ImGuiContextPtr _context;
    private SDLWindowPtr _mainWindow;
    private Delegate _renderDele = null!, _updateDele = null!;

    public unsafe bool Initialize(SDLWindowPtr windowWindow)
    {
        _mainWindow = windowWindow;
        _context = ImGui.CreateContext();
        ImGui.SetCurrentContext(_context);

        var io = ImGui.GetIO();
        io.BackendPlatformName = (u8*)_platformNameHandle.Pointer;
        io.BackendRendererName = (u8*)_platformNameHandle.Pointer;

        io.BackendFlags |= ImGuiBackendFlags.RendererHasTextures | ImGuiBackendFlags.RendererHasVtxOffset |
                           ImGuiBackendFlags.RendererHasViewports;

        io.ConfigFlags |= ImGuiConfigFlags.NavEnableKeyboard
                          | ImGuiConfigFlags.NavEnableGamepad
                          | ImGuiConfigFlags.DockingEnable
                          | ImGuiConfigFlags.ViewportsEnable;

        ImGuiImplSDL3.SetCurrentContext(_context);
        ImGuiImplSDL3.InitForOther((Hexa.NET.ImGui.Backends.SDL3.SDLWindow*)windowWindow.Handle);

        var platformIo = ImGui.GetPlatformIO();

        platformIo.RendererRenderWindow =
            Marshal.GetFunctionPointerForDelegate(_renderDele = OnRenderWindow).ToPointer();
        platformIo.RendererDestroyWindow =
            Marshal.GetFunctionPointerForDelegate(_updateDele = OnDestroyWindow).ToPointer();

        return true;
    }


    private unsafe void OnRenderWindow(ImGuiViewport* viewport, void* _)
    {
        var window = SDL.GetWindowFromID((u32)viewport->PlatformHandle);
        RenderWindow(window, viewport->DrawData);
    }

    private void RenderWindow(SDLWindowPtr window, ImDrawDataPtr drawData)
    {
        if (!surfaceManager.TryAcquireFrame(window, out var frame)) return;
        using (frame)
        {
            if (frame.Format != _pipeline!.OutputFormat)
            {
                LogFormatMismatchOnce(frame.Format);
                return;
            }

            var gpu = loader.Gpu;
            using var commands = gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor
            {
                Label = "ImGui Composite"
            });
            using (var pass = commands.BeginRenderPass(new RenderPassDescriptor
                   {
                       Label = "ImGui Composite",
                       ColorAttachments =
                       [
                           new RenderPassColorAttachment
                           {
                               View = frame.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store
                           }
                       ],
                   }))
            {
                RenderImDrawData(drawData, pass, new Vector2D<u32>(frame.Width, frame.Height));
            }

            commands.FinishAndSubmit(gpu.Queue);
            using var present = Instrumentation.NamedTrace("Presenting");
            frame.Present();
        }
    }

    private bool _formatMismatchLogged;

    // Every surface on one adapter picks its format by the same rule, so this only fires if a platform window ends
    // up on a display that reports different formats.
    private void LogFormatMismatchOnce(TextureFormat format)
    {
        if (_formatMismatchLogged) return;
        _formatMismatchLogged = true;
        logger.LogError("ImGui window surface uses {Format}, but the ImGui pipeline targets {PipelineFormat}; " +
                        "the window is not drawn", format, _pipeline!.OutputFormat);
    }

    private unsafe void OnDestroyWindow(ImGuiViewport* viewport)
    {
        var window = SDL.GetWindowFromID((u32)viewport->PlatformHandle);
        surfaceManager.ReleaseWindowSurface(window);
    }

    public void Teardown()
    {
        InvalidateDeviceObjects();
        ImGuiImplSDL3.Shutdown();
        ImGui.DestroyContext(_context);
    }


    public void NewFrame(UpdateInfo info, Vector2D<i32> framebufferSize)
    {
        _textureBindingFrame++;
        ImGui.SetCurrentContext(_context);
        var currentShader = shaderManager.GetCurrentShader<IImGuiShader>();
        var surfaceFormat = surfaceManager.GetSurfaceFormat(_mainWindow);
        if (_pipeline is null || !_pipeline.IsUpToDate(currentShader, surfaceFormat))
            CreateDeviceObjects(currentShader, surfaceFormat);

        var io = ImGui.GetIO();
        if (framebufferSize is { X: > 0, Y: > 0 })
            io.DisplaySize = new Vector2(framebufferSize.X, framebufferSize.Y);
        io.DisplayFramebufferScale = Vector2.One;

        io.DeltaTime = info.DeltaTime;
        ImGuiImplSDL3.NewFrame();
        ImGui.NewFrame();

        UpdateTexture(io.Fonts.TexData);
    }

    public void EndFrame(SDLWindowPtr mainWindow)
    {
        ImGui.Render();
        ImGui.EndFrame();

        try
        {
            if (ImGui.GetIO().ConfigFlags.HasFlag(ImGuiConfigFlags.ViewportsEnable))
            {
                ImGui.UpdatePlatformWindows();
                ImGui.RenderPlatformWindowsDefault();
            }

            RenderWindow(mainWindow, ImGui.GetDrawData());
        }
        finally
        {
            ReleaseExternalTextureBindings();
        }
    }

    public void OnEvent(ref AjivaEvent<SDLEvent> inputEvent)
    {
        if (ImGuiImplSDL3.ProcessEvent(
                ref Unsafe.As<SDLEvent, Hexa.NET.ImGui.Backends.SDL3.SDLEvent>(ref inputEvent.EventData)))
        {
        }
    }
}
