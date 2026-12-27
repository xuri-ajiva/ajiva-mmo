using System.Diagnostics;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Desktop.Platform;
using Engine.Client.Renderer;
using Engine.Client.Renderer.Renderers;
using Engine.Client.WebGpu;
using Engine.Common.Core;
using Engine.Common.Core.Systems;
using Hexa.NET.ImGui;
using Hexa.NET.SDL3;
using Silk.NET.Maths;

namespace Engine.Client.Desktop;

public class AjivaImGuiLayer : IAjivaLayer, IDisposable, IEventHandler<SDLEvent>
{
    private readonly ILogger<AjivaImGuiLayer> _logger;
    private readonly LayerStack _layerStack;

    private readonly GpuContext _gpu;
    private readonly GpuRetireQueue _retireQueue;
    private readonly GpuUploadQueue _uploadQueue;
    private readonly GpuLeakReporter _leakReporter;
    private readonly PeriodicUpdater _periodicUpdater;

    private ImFontPtr _quicksandFont;
    private readonly WindowingLayer _windowingLayer;
    private readonly ImGuiPlatform _imGuiPlatform;
    private readonly DebugPanels? _panels;

    public AjivaImGuiLayer(ILogger<AjivaImGuiLayer> logger, LayerStack layerStack, GpuContext gpu,
        GpuRetireQueue retireQueue, GpuUploadQueue uploadQueue, GpuLeakReporter leakReporter,
        PeriodicUpdater periodicUpdater,
        WindowingLayer windowingLayer, ImGuiPlatform imGuiPlatform,
        DebugPanels? panels = null)
    {
        _logger = logger;
        _layerStack = layerStack;
        _gpu = gpu;
        _retireQueue = retireQueue;
        _uploadQueue = uploadQueue;
        _leakReporter = leakReporter;
        _periodicUpdater = periodicUpdater;
        _windowingLayer = windowingLayer;
        _imGuiPlatform = imGuiPlatform;
        _panels = panels;
    }

    public unsafe void Attach()
    {
        _imGuiPlatform.Initialize(_windowingLayer.MainWindow);
        var io = ImGui.GetIO();
        io.ConfigFlags |= ImGuiConfigFlags.DockingEnable | ImGuiConfigFlags.ViewportsEnable;
        _quicksandFont = io.Fonts.AddFontFromFileTTF(Path.GetFullPath("Content/Quicksand-SemiBold.ttf"), 18);
        _renderUpdateHandle = _periodicUpdater.RegisterUpdate(UpdateCycle.Render, Render);
        var style = ImGui.GetStyle();
        style.FrameRounding = 4;
        style.FrameBorderSize = 1;
        // Windows that are dragged out look like those of the system.
        style.WindowRounding = 0.0f;
        style.Colors[(i32)ImGuiCol.WindowBg].W = 1.0f;
    }

    public void Update(UpdateInfo info)
    {
    }

    public void Detach()
    {
        _imGuiPlatform.Teardown();
        _renderUpdateHandle?.Dispose();
        _renderUpdateHandle = null;
    }

    private bool _enabled = true;
    private bool _showedFrame;
    public ref bool Enabled => ref _enabled;

    public void Render(UpdateInfo info)
    {
        if (!_layerStack.Attached) return;
        using var tracer = Instrumentation.Trace(ActivityKind.Client);

        var window = _windowingLayer.MainWindow;
        i32 width = 0, height = 0;
        SDL.GetWindowSize(window, ref width, ref height);

        try
        {
            Upload();
            _imGuiPlatform.NewFrame(info, new Vector2D<i32>(width, height));
            var renderTarget = new RenderTarget(_gpu.Queue);
            try
            {
                ActualRender(info, renderTarget);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Exception during rendering");
            }

            _imGuiPlatform.EndFrame(_windowingLayer.MainWindow);
            if (_showedFrame) return;
            _showedFrame = true;
            _logger.LogInformation("First frame {Seconds:F1} s after the start",
                (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalSeconds);
        }
        finally
        {
            Retire();
        }
    }

    /// <summary>The frame's Upload stage: GPU uploads the queue's pacing lets into this frame.</summary>
    private void Upload()
    {
        using var upload = Instrumentation.NamedTrace("Upload");
        _uploadQueue.RunFrame();
    }

    /// <summary>
    /// The frame's Retire stage: everything was submitted and presented, so GPU objects retired during the frame (from
    /// any thread) can be disposed now.
    /// </summary>
    private void Retire()
    {
        using var retire = Instrumentation.NamedTrace("Retire");
        _retireQueue.Flush();
        _leakReporter.ReportLeaks();
    }


    private void ActualRender(UpdateInfo info, RenderTarget target)
    {
        ImGui.PushFont(_quicksandFont, 0);
        ImGui.DockSpaceOverViewport(0, ImGui.GetMainViewport(), ImGuiDockNodeFlags.PassthruCentralNode);
        using var activity = Instrumentation.Instance?.StartActivity(ActivityKind.Client, name: "Queue");
        var showPanels = _panels is not { Shown: false };

        foreach (var layer in _layerStack.LayersSpan)
        {
            using var layers =
                Instrumentation.Instance?.StartActivity(ActivityKind.Client, name: layer.GetType().ToString());
            if (!layer.Enabled) continue;

            if (layer is IRenderLayer renderLayer)
            {
                ImGuiErrorRecoveryState recovery = default;
                ImGuiP.ErrorRecoveryStoreState(ref recovery);
                try
                {
                    using (Instrumentation.NamedTrace("rendering"))
                        renderLayer.Render(info, target);
                }
                catch (Exception e)
                {
                    RecoverImGuiState(ref recovery);
                    _logger.LogError(e, "Exception while rendering layer {LayerName}", layer.GetType().Name);
                }
            }

            if (showPanels && layer is IUiRenderLayer uiRenderLayer)
            {
                ImGuiErrorRecoveryState recovery = default;
                ImGuiP.ErrorRecoveryStoreState(ref recovery);
                try
                {
                    using (Instrumentation.NamedTrace("ui rendering"))
                        uiRenderLayer.RenderUi(info);
                }
                catch (Exception e)
                {
                    RecoverImGuiState(ref recovery);
                    _logger.LogError(e, "Exception while rendering UI layer {LayerName}", layer.GetType().Name);
                }
            }
        }

        ImGui.PopFont();

        if (ImGui.GetFrameCount() == 2) //seems to be the magic number for loading dock layouts
            ImGui.LoadIniSettingsFromDisk("imgui.ini");
    }

    private static void RecoverImGuiState(ref ImGuiErrorRecoveryState recovery)
    {
        var io = ImGui.GetIO();
        var prevAssert = io.ConfigErrorRecoveryEnableAssert;
        io.ConfigErrorRecoveryEnableAssert = false;
        try
        {
            ImGuiP.ErrorRecoveryTryToRecoverState(ref recovery);
        }
        finally
        {
            io.ConfigErrorRecoveryEnableAssert = prevAssert;
        }
    }

    private PeriodicUpdater.UpdateHandle? _renderUpdateHandle;

    public void Dispose()
    {
        _renderUpdateHandle?.Dispose();
    }

    public void OnEvent(ref AjivaEvent<SDLEvent> inputEvent)
    {
        _imGuiPlatform.OnEvent(ref inputEvent);
        var io = ImGui.GetIO();
        if (io.WantCaptureKeyboard || io.WantCaptureMouse) inputEvent.Handled = true;
    }
}