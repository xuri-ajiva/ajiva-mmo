using System.Numerics;
using Engine.Editor.Documents;
using Engine.Client.Renderer;
using Hexa.NET.ImGui;
using Xunit;

namespace Tests.Editor;

/// <summary>Drives the dialog with the keyboard, in an ImGui context without a window.</summary>
public sealed class UnsavedChangesTests : IDisposable
{
    private readonly PreviewKit _kit = new();
    private readonly ImGuiContextPtr _context = ImGui.CreateContext();
    private readonly List<string> _done = [];
    private readonly UnsavedChanges _dialog;
    private Func<bool> _save = () => true;

    public UnsavedChangesTests()
    {
        ImGui.SetCurrentContext(_context);
        var io = ImGui.GetIO();
        unsafe { io.IniFilename = null; }
        io.DisplaySize = new Vector2(1280, 720);
        io.ConfigFlags |= ImGuiConfigFlags.NavEnableKeyboard;
        io.BackendFlags |= ImGuiBackendFlags.RendererHasTextures;
        _dialog = new UnsavedChanges
        {
            Save = _ => Did("save", _save()), SaveMaterials = () => Did("materials", true),
            CloseWorld = _ => Did("close", true), Quit = () => Did("quit", true),
        };
        Frames(2);
    }

    public void Dispose()
    {
        ImGui.DestroyContext(_context);
        _kit.Dispose();
    }

    private bool Did(string what, bool result)
    {
        _done.Add(what);
        return result;
    }

    private void Frames(i32 count)
    {
        for (var i = 0; i < count; i++)
        {
            ImGui.GetIO().DeltaTime = 1 / 60f;
            ImGui.NewFrame();
            _dialog.Render();
            ImGui.Render();
        }
    }

    private void Press(ImGuiKey key)
    {
        ImGui.GetIO().AddKeyEvent(key, true);
        Frames(2);
        ImGui.GetIO().AddKeyEvent(key, false);
        Frames(3);
    }

    /// <summary>The first button; an arrow key has to show the focus before a key can press it.</summary>
    private void PressSave()
    {
        Press(ImGuiKey.RightArrow);
        Press(ImGuiKey.LeftArrow);
        Press(ImGuiKey.Space);
    }

    private static bool Asks => ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel);

    [Fact]
    public void Saving_writes_everything_and_then_quits()
    {
        _dialog.AskToQuit([_kit.World], ["a.level.json", "red"]);
        Frames(5);
        Assert.True(Asks);
        Assert.Empty(_done);

        PressSave();
        Assert.Equal(["materials", "save", "quit"], _done);
        Assert.False(Asks);
    }

    [Fact]
    public void Not_saving_only_closes()
    {
        _dialog.AskToClose(_kit.World, "a.level.json");
        Frames(5);
        Press(ImGuiKey.RightArrow);
        Press(ImGuiKey.Space);
        Assert.Equal(["close"], _done);
        Assert.False(Asks);
    }

    [Fact]
    public void Another_project_opens_once_the_changes_in_this_one_are_saved()
    {
        _dialog.AskToLeaveProject([_kit.World], ["a.level.json"], () => Did("open", true));
        Frames(5);
        PressSave();
        Assert.Equal(["materials", "save", "open"], _done);

        _dialog.AskToLeaveProject([_kit.World], ["a.level.json"], () => Did("open", true));
        Frames(5);
        Press(ImGuiKey.Escape);
        Assert.Equal(3, _done.Count);
    }

    [Fact]
    public void Cancelling_keeps_everything_open()
    {
        _dialog.AskToQuit([_kit.World], ["a.level.json"]);
        Frames(5);
        Press(ImGuiKey.Escape);
        Assert.False(Asks);
        _dialog.Continue();
        Assert.Empty(_done);
    }

    [Fact]
    public void A_document_without_a_file_gets_a_name_first()
    {
        _save = () => _done.Count > 0;
        _dialog.AskToClose(_kit.World, "Untitled.level.json");
        Frames(5);
        PressSave();
        Assert.Equal(["save"], _done);
        Assert.False(Asks);

        _dialog.Continue();
        Assert.Equal(["save", "save", "close"], _done);
    }

    [Fact]
    public void A_file_that_cannot_be_written_keeps_it_open_and_asks_again()
    {
        var tried = 0;
        _save = () => tried++ == 0 ? throw new IOException("The disk is full.") : true;
        _dialog.AskToClose(_kit.World, "a.level.json");
        Frames(5);
        PressSave();
        Assert.Equal(1, tried);
        Assert.True(Asks);
        Assert.Empty(_done);

        PressSave();
        Assert.Equal(["save", "close"], _done);
    }
}
