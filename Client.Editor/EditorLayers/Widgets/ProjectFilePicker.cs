using System.Numerics;
using Client.Editor.Workspace;
using Hexa.NET.ImGui;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>A "..." button that lists the project's files with some extensions, to pick one instead of dragging it.</summary>
internal sealed class ProjectFilePicker(params string[] extensions)
{
    private string _filter = "";
    private string[] _files = [];

    /// <param name="file">The full path of the file that was picked in this frame.</param>
    /// <param name="browse">Whether the asset browser was asked for instead.</param>
    public bool Button(string id, out string file, out bool browse)
    {
        (file, browse) = ("", false);
        ImGui.PushID(id);
        if (ImGui.SmallButton("..."))
        {
            var root = EditorPaths.FindResourcesRoot();
            _filter = "";
            _files = Directory.Exists(root)
                ? [.. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                    .Where(path => extensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
                    .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).Order(StringComparer.OrdinalIgnoreCase)]
                : [];
            ImGui.OpenPopup("files");
        }

        ImGui.SetItemTooltip("Pick one of the project's files");
        if (ImGui.BeginPopup("files"))
        {
            if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
            ImGui.SetNextItemWidth(320);
            ImGui.InputTextWithHint("##filter", $"filter {_files.Length} files", ref _filter, 128);
            if (ImGui.BeginChild("list", new Vector2(320, 240), ImGuiChildFlags.Borders))
                foreach (var candidate in _files)
                    if (candidate.Contains(_filter, StringComparison.OrdinalIgnoreCase) && ImGui.Selectable(candidate))
                        file = Path.GetFullPath(Path.Combine(EditorPaths.FindResourcesRoot(), candidate));
            ImGui.EndChild();
            browse = ImGui.Button("Show in the catalog");
            if (browse || file.Length > 0) ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }

        ImGui.PopID();
        return file.Length > 0;
    }
}
