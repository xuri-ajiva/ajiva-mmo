using System.Numerics;
using Engine.Client.Renderer;
using Hexa.NET.ImGui;

namespace Engine.Editor.Documents;

/// <summary>
/// Asks what to do with changes that closing would lose, and closes once that is settled. A document without a file
/// needs a name first, so saving can take several rounds: <see cref="Continue"/> goes on after each.
/// </summary>
internal sealed class UnsavedChanges
{
    private const string Title = "Unsaved changes";
    private static readonly Vector4 ProblemColor = new(1f, 0.45f, 0.35f, 1f);

    private sealed record Closing(IReadOnlyList<RenderWorld> Worlds, IReadOnlyList<string> Names, string What, Action? Then);

    private Closing? _closing;
    private bool _open;
    private string? _problem;

    /// <summary>Saves what is open in a world. False if it has no file yet and is given one first: then <see cref="Continue"/> or <see cref="Cancel"/> follows.</summary>
    public required Func<RenderWorld, bool> Save { get; init; }

    public required Action SaveMaterials { get; init; }
    public required Action<RenderWorld> CloseWorld { get; init; }
    public required Action Quit { get; init; }

    public void AskToClose(RenderWorld world, string name) => Ask(new Closing([world], [name], "the tab", Then: null));

    /// <param name="names">What has changes: the documents in <paramref name="worlds"/> and materials.</param>
    public void AskToQuit(IReadOnlyList<RenderWorld> worlds, IReadOnlyList<string> names) =>
        Ask(new Closing(worlds, names, "the editor", Quit));

    /// <inheritdoc cref="AskToQuit"/>
    /// <param name="open">Opens the other project, once the changes in this one are saved or given up.</param>
    public void AskToLeaveProject(IReadOnlyList<RenderWorld> worlds, IReadOnlyList<string> names, Action open) =>
        Ask(new Closing(worlds, names, "the project", open));

    private void Ask(Closing closing)
    {
        _closing = closing;
        _open = true;
        _problem = null;
    }

    public void Cancel() => _closing = null;

    /// <summary>Saves what is still to be saved and closes; does nothing when nothing is being closed.</summary>
    public void Continue()
    {
        if (_closing is not { } closing) return;
        try
        {
            if (closing.Then is not null) SaveMaterials();
            foreach (var world in closing.Worlds)
                if (!Save(world)) return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Ask(closing);
            _problem = $"Not saved: {e.Message}";
            return;
        }

        Close(closing);
    }

    private void Close(Closing closing)
    {
        _closing = null;
        if (closing.Then is { } then) then();
        else
            foreach (var world in closing.Worlds) CloseWorld(world);
    }

    public void Render()
    {
        if (_open) ImGui.OpenPopup(Title);
        _open = false;
        if (!ImGui.BeginPopupModal(Title, ImGuiWindowFlags.AlwaysAutoResize)) return;

        if (_closing is not { } closing)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.Text($"Closing {closing.What} loses the changes in:");
        foreach (var name in closing.Names) ImGui.BulletText(name);
        if (_problem is not null) ImGui.TextColored(ProblemColor, _problem);
        ImGui.Separator();

        if (ImGui.Button("Save"))
        {
            Continue();
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button("Don't save"))
        {
            Close(closing);
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            Cancel();
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }
}
