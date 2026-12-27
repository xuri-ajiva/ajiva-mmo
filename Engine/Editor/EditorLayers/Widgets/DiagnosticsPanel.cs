using System.Numerics;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Desktop;
using Engine.Client.Desktop.Platform;
using Engine.Client.WebGpu;
using Hexa.NET.ImGui;

namespace Engine.Editor.EditorLayers.Widgets;

/// <summary>What the client's frame is made of: frame times and uploads, its layers, and the garbage collector.</summary>
internal sealed class DiagnosticsPanel(LayerStack layerStack, GpuUploadQueue uploadQueue) : IEditorWidget, IDisposable
{
    private const i32 FrameHistory = 300;

    private readonly f32[] _frameTimes = new f32[FrameHistory];
    private readonly UploadFrame[] _frameUploads = new UploadFrame[FrameHistory];
    private UploadFrame _previousUpload;
    private i32 _latestFrame;

    private bool _windowOpen, _demoOpen;
    private CancellationTokenSource? _stressTest;
    private i64 _allocated;

    public void RenderMenu()
    {
        if (!ImGui.BeginMenu("View")) return;
        ImGui.MenuItem("Diagnostics", string.Empty, ref _windowOpen);
        ImGui.EndMenu();
    }

    public void Render()
    {
        RecordFrame();
        if (_demoOpen) ImGui.ShowDemoWindow(ref _demoOpen);
        if (!_windowOpen) return;
        if (ImGui.Begin("Diagnostics", ref _windowOpen))
        {
            RenderFrameTimes();
            ImGui.SeparatorText("Layers");
            RenderLayers();
            ImGui.SeparatorText("Garbage collector");
            RenderCollector();
            ImGui.Separator();
            ImGui.Checkbox("ImGui demo", ref _demoOpen);
        }

        ImGui.End();
    }

    /// <summary>
    /// A frame's delta time measures the frame before it, so that frame's uploads are stored next to it: a spike and the
    /// marker of the uploads that caused it land on the same point of the graph.
    /// </summary>
    private void RecordFrame()
    {
        _latestFrame = (_latestFrame + 1) % FrameHistory;
        _frameTimes[_latestFrame] = ImGui.GetIO().DeltaTime * 1000;
        _frameUploads[_latestFrame] = _previousUpload;
        _previousUpload = uploadQueue.LastFrame;
    }

    /// <summary>Frame times, oldest first, with a vertical marker on each frame that uploaded to the GPU.</summary>
    private void RenderFrameTimes()
    {
        const f32 maxMilliseconds = 50;
        var framerate = ImGui.GetIO().Framerate;
        ImGui.Text($"{1000 / framerate:N3} ms/frame ({framerate:N1} FPS)");
        var oldest = (_latestFrame + 1) % FrameHistory;
        ImGui.PlotLines("##frameTimes", ref _frameTimes[0], FrameHistory, oldest, "Frame Times", 0, maxMilliseconds,
            new Vector2(ImGui.GetContentRegionAvail().X, 80));

        var padding = ImGui.GetStyle().FramePadding;
        var min = ImGui.GetItemRectMin() + padding;
        var max = ImGui.GetItemRectMax() - padding;
        var step = (max.X - min.X) / (FrameHistory - 1);
        var hovered = ImGui.IsItemHovered() ? (i32)MathF.Round((ImGui.GetMousePos().X - min.X) / step) : -1;
        var drawList = ImGui.GetWindowDrawList();
        for (var i = 0; i < FrameHistory; i++)
        {
            var upload = _frameUploads[(oldest + i) % FrameHistory];
            if (upload.IsEmpty) continue;
            // Brighter for more bytes: 1 KiB is faint, 64 MiB and more is solid.
            var strength = Math.Clamp((MathF.Log2(Math.Max(1, upload.Bytes)) - 10) / 16, 0.25f, 1);
            var x = min.X + i * step;
            drawList.AddLine(new Vector2(x, min.Y), new Vector2(x, max.Y),
                ImGui.GetColorU32(new Vector4(1f, .55f, .1f, strength)), i == hovered ? 3 : 1);
        }

        var pending = uploadQueue.PendingCount;
        ImGui.Text(pending > 0
            ? $"Uploads: {pending} queued ({uploadQueue.PendingBytes / (1024.0 * 1024):0.0} MiB), {uploadQueue.Pacing}"
            : $"Uploads: none queued, {uploadQueue.Pacing}");
        if (hovered is >= 0 and < FrameHistory && _frameUploads[(oldest + hovered) % FrameHistory] is { IsEmpty: false } frame)
            ImGui.Text($"That frame: {frame.Uploads} uploads, {frame.Bytes / (1024.0 * 1024):0.00} MiB, {frame.Milliseconds:0.00} ms");
    }

    private void RenderLayers()
    {
        foreach (var layer in layerStack.Layers)
        {
            // Without these there is no window to turn them on again.
            ImGui.BeginDisabled(layer is AjivaImGuiLayer or WindowingLayer or EditorLayer);
            ImGui.Checkbox(layer.GetType().Name, ref layer.Enabled);
            ImGui.EndDisabled();
        }
    }

    private void RenderCollector()
    {
        if (ImGui.Button("Collect")) GC.Collect();
        ImGui.SameLine();
        if (_stressTest is null)
        {
            if (ImGui.Button("Start stress test")) StartStressTest();
        }
        else if (ImGui.Button("Stop stress test")) Dispose();

        ImGui.Text($"Pauses: {GC.GetTotalPauseDuration().TotalMilliseconds:N0} ms in all, collections: " +
                   $"{GC.CollectionCount(0)} / {GC.CollectionCount(1)} / {GC.CollectionCount(2)}");
        if (_stressTest is not null) ImGui.Text($"Allocated by the test: {Volatile.Read(ref _allocated):N0} objects");
    }

    /// <summary>Makes garbage on every core, to see and hear what the collector's pauses do.</summary>
    private void StartStressTest()
    {
        _allocated = 0;
        _stressTest = new CancellationTokenSource();
        var token = _stressTest.Token;
        new Thread(() =>
        {
            while (!token.IsCancellationRequested)
                Parallel.For(0, 10_000, i =>
                {
                    var array = new object[1000];
                    for (var index = 0; index < array.Length; index++) array[index] = (object[])[i, index];
                    // Each entry is an array and two boxed numbers.
                    Interlocked.Add(ref _allocated, array.Length * 3 + 1);
                });
        }) { Name = "GC stress test", IsBackground = true }.Start();
    }

    public void Dispose()
    {
        _stressTest?.Cancel();
        _stressTest?.Dispose();
        _stressTest = null;
    }
}
