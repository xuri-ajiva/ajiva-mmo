using System.Diagnostics;
using System.Numerics;
using Client.Assets;
using Client.Renderer;
using Client.Renderer.Resources;
using Common.Assets;
using Hexa.NET.ImGui;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>
/// The asset client and the GPU resources made from assets: connection, downloads, the level load, and per asset the
/// handles still alive. Snapshots refresh a few times a second, not every frame.
/// </summary>
public class AssetWidgets(
    AssetClient client,
    AssetConnection connection,
    AssetClientConfiguration configuration,
    Scene scene,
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
        {
            Refresh();
            RenderConnection();
            RenderLevel();
            RenderDownloads();
            RenderResources();
        }

        ImGui.End();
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
        if (ImGui.Button("Reload level")) scene.LoadLevel(level.Level);
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Release unused GPU resources")) scene.Assets.Trim();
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
        ImGui.TableSetupColumn("Kind", ImGuiTableColumnFlags.WidthFixed, 60);
        ImGui.TableSetupColumn("Name");
        ImGui.TableSetupColumn("Handles", ImGuiTableColumnFlags.WidthFixed, 60);
        ImGui.TableSetupColumn("GPU size", ImGuiTableColumnFlags.WidthFixed, 80);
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

    private static string FormatBytes(u64 bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KiB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.0} MiB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.00} GiB",
    };
}
