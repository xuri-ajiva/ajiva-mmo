using System.Numerics;
using Client.Editor.Assets;
using Common.Assets;
using Hexa.NET.ImGui;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>
/// Cooks prefabs and models from source files and publishes them to the asset server (<see cref="SourcePublisher"/>),
/// on request or whenever the files change. Clients following the catalog show the result at once.
/// </summary>
internal sealed class PublishWidgets(SourcePublisher publisher) : IEditorWidget
{
    private static readonly Vector4 Good = new(.5f, .9f, .5f, 1f);
    private static readonly Vector4 Bad = new(.9f, .4f, .4f, 1f);

    private bool _windowOpen;
    private string _path = publisher.ConfiguredInput.Path;
    private string _source = publisher.ConfiguredInput.Source ?? "";
    private string _key = publisher.ConfiguredInput.Key ?? "";
    private f32 _scale = publisher.ConfiguredInput.Scale;
    private i32 _quality = publisher.ConfiguredInput.Bc7UberLevel;
    private string? _watchError;

    public void RenderMenu()
    {
        if (!ImGui.BeginMenu("Assets"))
            return;
        ImGui.MenuItem("Publish Sources", string.Empty, ref _windowOpen);
        ImGui.EndMenu();
    }

    public void Render()
    {
        if (!_windowOpen)
            return;

        // End must follow every Begin, also when Begin returns false (collapsed, or a hidden dock tab).
        if (ImGui.Begin("Publish Sources", ref _windowOpen))
            RenderContent();

        ImGui.End();
    }

    internal void RenderContent()
    {
        RenderInput();
        RenderActions();
        RenderResult();
    }

    private void RenderInput()
    {
        // A watch keeps the input it was started with, so the fields must not say something else meanwhile.
        ImGui.BeginDisabled(publisher.IsWatching);
        ImGui.InputText("Path", ref _path, 512);
        ImGui.SetItemTooltip("A model, a *.prefab.json, a *.wav, or a folder of prefabs, levels and sounds. Drop a file here from the Asset Browser.");
        if (EditorDragDrop.TryAcceptFile(out var file, AssetType.Prefab, AssetType.Level, AssetType.Mesh, AssetType.Material,
                AssetType.Sound))
            (_path, _source, _key) = (file, "", "");
        ImGui.InputTextWithHint("Source folder", "the path's folder", ref _source, 512);
        ImGui.SetItemTooltip("Models and textures get their keys from their place below this folder.");
        ImGui.InputTextWithHint("Key", "the file name", ref _key, 128);
        ImGui.SetItemTooltip("For a single model or prefab; a model's level is <key>/level.");
        ImGui.InputFloat("Model scale", ref _scale);
        ImGui.SliderInt("BC7 quality", ref _quality, 0, 4);
        ImGui.EndDisabled();
    }

    private void RenderActions()
    {
        ImGui.BeginDisabled(!publisher.CanPublish || publisher.IsBusy || _path.Length == 0);
        if (ImGui.Button("Cook and publish")) publisher.Publish(Input());
        ImGui.EndDisabled();
        ImGui.SameLine();

        var watch = publisher.IsWatching;
        if (!ImGui.Checkbox("Publish when files change", ref watch)) return;
        _watchError = null;
        if (!watch)
        {
            publisher.StopWatching();
            return;
        }

        try
        {
            publisher.Watch(Input());
        }
        catch (Exception e) when (e is ArgumentException or IOException)
        {
            _watchError = e.Message;
        }
    }

    private void RenderResult()
    {
        if (_watchError is { } error) Wrapped(Bad, $"Not watching: {error}");

        if (!publisher.CanPublish)
            ImGui.TextDisabled("Publishing needs a connection to the asset server and the cluster's token key.");
        else if (publisher.IsBusy)
            ImGui.Text("Cooking and publishing...");
        else if (publisher.Last is { Error: { } failure } failed)
            Wrapped(Bad, $"{failed.Cooked} was not published: {failure}");
        else if (publisher.Last is { } last)
            Wrapped(Good, $"{last.Cooked} published as revision {last.Revision}, {last.Elapsed.TotalMilliseconds:F0} ms " +
                          "after the request or the last file change");
    }

    private static void Wrapped(Vector4 color, string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.PushTextWrapPos();
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.PopStyleColor();
    }

    private SourceCookInput Input() => new(_path, NullIfEmpty(_source), NullIfEmpty(_key), _scale, _quality);

    private static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;
}
