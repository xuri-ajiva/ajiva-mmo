using System.Diagnostics;
using System.Numerics;
using Client.Renderer;
using Client.Renderer.Renderers;
using Client.Renderer.Resources;
using Client.WebGpu;
using Common.Assets;
using Hexa.NET.ImGui;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>
/// The asset client and the GPU resources made from assets: connection, downloads, the level load, upload pacing, and
/// per asset the handles still alive. Snapshots refresh a few times a second, not every frame.
/// </summary>
public class AssetWidgets(
    AssetClient client,
    AssetConnection connection,
    AssetClientConfiguration configuration,
    Scene scene,
    GpuUploadQueue uploads,
    ResourceManager resources,
    ILogger<AssetWidgets> logger) : IEditorWidget, IEditorWidgetStatusRight
{
    private const i32 MaxDownloadsShown = 64;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(250);
    private static readonly Vector4 Good = new(.5f, .9f, .5f, 1f);
    private static readonly Vector4 Bad = new(.9f, .4f, .4f, 1f);
    private static readonly Vector4 Busy = new(.9f, .8f, .4f, 1f);

    private bool _windowOpen;
    private i64 _lastRefresh;
    private AssetClientStats _stats;
    private AssetDownloadInfo[] _downloads = [];
    private List<AssetResourceInfo> _resources = [];
    private Task<i32>? _cacheCount;

    public void RenderMenu()
    {
        if (!ImGui.BeginMenu("Assets"))
            return;
        ImGui.MenuItem("Asset Client", string.Empty, ref _windowOpen);
        ImGui.EndMenu();
    }

    public void RenderStatusRight()
    {
        if (connection.Address is null) return;
        var stats = client.Stats;
        ImGui.TextColored(stats.Connected ? Good : Bad, stats.QueuedBlobs > 0
            ? $"Assets: {stats.QueuedBlobs} downloading"
            : stats.Connected ? "Assets: online" : "Assets: offline");
    }

    public void Render()
    {
        if (!_windowOpen)
            return;

        // End must follow every Begin, also when Begin returns false (collapsed, or a hidden dock tab).
        if (ImGui.Begin("Asset Client", ref _windowOpen))
            RenderContent();

        ImGui.End();
    }

    internal void RenderContent()
    {
        Refresh();
        RenderConnection();
        RenderLevel();
        RenderUploads();
        RenderDownloads();
        RenderMemory();
        RenderResources();
        RenderBuiltIns();
    }

    private void Refresh()
    {
        if (Stopwatch.GetElapsedTime(_lastRefresh) < RefreshInterval) return;
        _lastRefresh = Stopwatch.GetTimestamp();
        _stats = client.Stats;
        _downloads = client.Downloads(MaxDownloadsShown);
        _resources = scene.Assets?.Snapshot() ?? [];
        _resources.Sort((a, b) => a.Kind != b.Kind ? a.Kind.CompareTo(b.Kind) : b.GpuBytes.CompareTo(a.GpuBytes));
    }

    private void RenderConnection()
    {
        if (connection.Address is not { } address)
        {
            ImGui.TextColored(Bad, $"No asset server configured ({AssetClientConfiguration.Section}:Address).");
            return;
        }

        ImGui.Text($"Server: {address}");
        ImGui.SameLine();
        ImGui.TextColored(_stats.Connected ? Good : Bad, _stats.Connected ? "connected" : "disconnected");
        ImGui.Text($"Received: {_stats.BlobsReceived} blobs, {FormatBytes(_stats.BytesReceived)}");
        ImGui.Text($"Pending closures: {_stats.PendingClosures}   Queued blobs: {_stats.QueuedBlobs}   " +
                   $"Credit: {FormatBytes((u64)Math.Max(0, _stats.OutstandingCredit))}");

        ImGui.Text($"Cache: {configuration.CacheFolder ?? "in memory"}");
        if (configuration.ReadOnlyBlobFolder is { Length: > 0 } readOnlyStore)
            ImGui.Text($"Read-only store: {readOnlyStore}");
        ImGui.SameLine();
        switch (_cacheCount)
        {
            case { IsCompletedSuccessfully: true, Result: var count }:
                ImGui.Text($"{count} blobs");
                break;
            case { IsFaulted: true }:
                ImGui.TextColored(Bad, "count failed");
                break;
            case { IsCompleted: false }:
                ImGui.Text("counting...");
                break;
        }

        ImGui.SameLine();
        ImGui.BeginDisabled(_cacheCount is { IsCompleted: false });
        if (ImGui.SmallButton("Count blobs")) _cacheCount = CountCacheAsync();
        ImGui.EndDisabled();
    }

    private Task<i32> CountCacheAsync() => Task.Run(() =>
    {
        try
        {
            return client.Blobs.Enumerate().Count();
        }
        catch (Exception e)
        {
            logger.LogError(e, "Counting the asset cache failed");
            throw;
        }
    });

    private void RenderLevel()
    {
        ImGui.SeparatorText("Level");
        if (scene.Assets is null)
        {
            ImGui.Text("Levels load from model files (no asset source).");
            return;
        }

        if (scene.AssetLevel is not { } level)
        {
            ImGui.Text("No level loaded from assets.");
            return;
        }

        switch (level.Phase)
        {
            case LevelLoadPhase.Loading:
                ImGui.TextColored(Busy,
                    $"{level.Level}: loading for {Stopwatch.GetElapsedTime(level.StartedAt).TotalSeconds:0.0} s");
                break;
            case LevelLoadPhase.Streaming:
                var pending = scene.PendingUploads;
                ImGui.TextColored(Busy, $"{level.Level}: drawn, {level.Uploads - pending} of {level.Uploads} " +
                                        $"meshes and textures in, {Stopwatch.GetElapsedTime(level.StartedAt).TotalSeconds:0.0} s");
                ImGui.ProgressBar(level.Uploads == 0 ? 1 : 1 - (f32)pending / level.Uploads, new Vector2(240, 0));
                break;
            case LevelLoadPhase.Loaded:
                ImGui.TextColored(Good, $"{level.Level}: revision {level.Revision}, {level.Assets} assets, " +
                                        $"{level.Draws} draws, {level.Duration?.TotalSeconds:0.00} s");
                break;
            case LevelLoadPhase.Failed:
                ImGui.TextColored(Bad, $"{level.Level}: failed after {level.Duration?.TotalSeconds:0.00} s");
                ImGui.TextWrapped(level.Error ?? string.Empty);
                break;
        }

        ImGui.BeginDisabled(level.Phase == LevelLoadPhase.Loading);
        if (ImGui.Button("Reload level")) scene.ReloadLevel(level.Level, level.Root.Seed);
        ImGui.SetItemTooltip("Unloads the level, releases its GPU resources and loads it again, uploading everything.");
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Release unused GPU resources")) scene.Assets.Trim();

        var drawPending = scene.DrawPendingMeshes;
        if (ImGui.Checkbox("Draw meshes still uploading as boxes", ref drawPending)) scene.DrawPendingMeshes = drawPending;
    }

    private void RenderUploads()
    {
        ImGui.SeparatorText("GPU uploads");
        var immediate = uploads.Pacing == UploadPacing.Immediate;
        if (ImGui.RadioButton("In the frame's Upload stage", !immediate)) uploads.Pacing = UploadPacing.FrameStage;
        ImGui.SameLine();
        if (ImGui.RadioButton("Immediately on the loader thread", immediate)) uploads.Pacing = UploadPacing.Immediate;

        var maxUploads = uploads.MaxUploadsPerFrame;
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderInt("Uploads per frame (0 = all)", ref maxUploads, 0, 64))
            uploads.MaxUploadsPerFrame = maxUploads;

        var maxMegabytes = uploads.MaxBytesPerFrame / (1024f * 1024f);
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderFloat("MiB per frame (0 = any)", ref maxMegabytes, 0, 256, "%.1f"))
            uploads.MaxBytesPerFrame = (u64)(maxMegabytes * 1024 * 1024);

        var paused = uploads.Paused;
        if (ImGui.Checkbox("Hold uploads", ref paused)) uploads.Paused = paused;
        ImGui.SameLine();
        ImGui.BeginDisabled(!paused);
        if (ImGui.Button("Step one frame")) uploads.StepOnce = true;
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.Text($"{uploads.PendingCount} queued, {FormatBytes(uploads.PendingBytes)}");

        if (ImGui.Button("One per frame"))
            SetPacing(UploadPacing.FrameStage, maxUploads: 1, paused: false);
        ImGui.SameLine();
        if (ImGui.Button("All at once"))
        {
            // Hold everything the reload queues, then let it into a single frame with Release.
            SetPacing(UploadPacing.FrameStage, maxUploads: 0, paused: true);
            if (scene.AssetLevel is { Phase: not LevelLoadPhase.Loading } level) scene.ReloadLevel(level.Level, level.Root.Seed);
        }

        ImGui.SameLine();
        ImGui.BeginDisabled(!paused);
        if (ImGui.Button("Release")) uploads.Paused = false;
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("No limits"))
            SetPacing(UploadPacing.FrameStage, maxUploads: 0, paused: false);

        void SetPacing(UploadPacing pacing, i32 maxUploads, bool paused)
        {
            uploads.Pacing = pacing;
            uploads.MaxUploadsPerFrame = maxUploads;
            uploads.MaxBytesPerFrame = 0;
            uploads.Paused = paused;
        }
    }

    private void RenderDownloads()
    {
        if (!ImGui.CollapsingHeader($"Downloads ({_stats.QueuedBlobs})###downloads")) return;
        if (_downloads.Length == 0)
        {
            ImGui.Text("Nothing queued.");
            return;
        }

        foreach (var download in _downloads)
        {
            var fraction = download.Size == 0 ? 0f : (f32)download.Received / download.Size;
            ImGui.ProgressBar(fraction, new Vector2(160, 0),
                download.Size == 0 ? "queued" : $"{FormatBytes(download.Received)} / {FormatBytes(download.Size)}");
            ImGui.SameLine();
            ImGui.Text(download.Blob.ToString());
        }

        if (_stats.QueuedBlobs > _downloads.Length)
            ImGui.Text($"... and {_stats.QueuedBlobs - _downloads.Length} more");
    }

    private void RenderMemory()
    {
        if (scene.Assets?.Details is not { } details || !ImGui.CollapsingHeader("GPU memory", ImGuiTreeNodeFlags.DefaultOpen)) return;

        u64 textures = 0, meshes = 0;
        foreach (var resource in _resources)
        {
            if (resource.Kind == AssetResourceKind.Texture) textures += resource.GpuBytes;
            else meshes += resource.GpuBytes;
        }

        var used = textures + meshes;
        ImGui.ProgressBar((f32)used / Math.Max(1, details.Budget), new Vector2(-1, 0),
            $"{FormatBytes(used)} of {FormatBytes(details.Budget)}");
        ImGui.Text($"Textures: {FormatBytes(textures)}   Meshes: {FormatBytes(meshes)}");
        var state = details.State;
        if (state.Refused > 0)
            ImGui.TextColored(Bad, $"{state.Refused} parts that show don't fit: {FormatBytes(state.RefusedBytes)}");
        else if (state.Waiting > 0)
            ImGui.TextColored(Busy, $"Loading {state.Waiting} parts: {FormatBytes(state.WaitingBytes)}");
        else
            ImGui.TextColored(Good, "Everything that shows is loaded.");

        var megabytes = (i32)(details.Budget >> 20);
        if (ImGui.SliderInt("Budget (MiB)", ref megabytes, 16, 8192, "%d", ImGuiSliderFlags.Logarithmic | ImGuiSliderFlags.AlwaysClamp))
            details.Budget = (u64)megabytes << 20;
        ImGui.SetItemTooltip("For meshes and textures, until the editor closes. Assets:GpuMemory sets it for good.\n" +
                             "Render Settings > Color by > Loaded detail shows what is missing where.");
    }

    private void RenderResources()
    {
        if (scene.Assets is null) return;

        i32 textures = 0, meshes = 0, handles = 0;
        u64 textureBytes = 0, meshBytes = 0;
        foreach (var resource in _resources)
        {
            handles += resource.Handles;
            if (resource.Kind == AssetResourceKind.Texture)
            {
                textures++;
                textureBytes += resource.GpuBytes;
            }
            else
            {
                meshes++;
                meshBytes += resource.GpuBytes;
            }
        }

        if (!ImGui.CollapsingHeader(
                $"GPU resources: {textures} textures ({FormatBytes(textureBytes)}), {meshes} meshes " +
                $"({FormatBytes(meshBytes)}), {handles} handles###resources"))
            return;

        if (!ImGui.BeginTable("assetResources", 4,
                ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY,
                new Vector2(0, 320)))
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Kind", ImGuiTableColumnFlags.WidthFixed, 60f);
        ImGui.TableSetupColumn("Name");
        ImGui.TableSetupColumn("Handles", ImGuiTableColumnFlags.WidthFixed, 60f);
        ImGui.TableSetupColumn("GPU size", ImGuiTableColumnFlags.WidthFixed, 80f);
        ImGui.TableHeadersRow();
        foreach (var resource in _resources)
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            ImGui.Text(resource.Kind.ToString());
            ImGui.TableSetColumnIndex(1);
            ImGui.Text(resource.Name);
            ImGui.TableSetColumnIndex(2);
            if (resource.Handles == 0) ImGui.TextColored(Busy, "0");
            else ImGui.Text(resource.Handles.ToString());
            ImGui.TableSetColumnIndex(3);
            ImGui.Text(FormatBytes(resource.GpuBytes));
        }

        ImGui.EndTable();
    }

    private void RenderBuiltIns()
    {
        if (!ImGui.CollapsingHeader("Built-in resources")) return;

        foreach (var (name, vertexBytes, indexBytes) in resources.BuiltInMeshes)
            ImGui.Text($"{name}: {FormatBytes(vertexBytes)} vertices, {FormatBytes(indexBytes)} indices");

        const f32 size = 96;
        var perRow = Math.Max(1, (i32)(ImGui.GetContentRegionAvail().X / (size + ImGui.GetStyle().ItemSpacing.X)));
        var textures = resources.BuiltInTextures;
        for (var i = 0; i < textures.Count; i++)
        {
            if (i % perRow != 0) ImGui.SameLine();
            unsafe
            {
                ImGui.Image(new ImTextureRef(texId: textures[i].View.ImGuiId), new Vector2(size));
            }

            ImGui.SetItemTooltip(textures[i].Name);
        }
    }

    private static string FormatBytes(u64 bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KiB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.0} MiB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.00} GiB",
    };
}
