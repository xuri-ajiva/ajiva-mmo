namespace Client.Editor.EditorLayers.Widgets;

public interface IEditorWidget
{
    void Render();
    void RenderMenu();
}

/// <summary>A widget with something to lose when the editor closes.</summary>
public interface IQuitGuard
{
    /// <summary>Returns whether the editor has to stay open for now; the widget then asks the user and closes it itself.</summary>
    bool HoldsQuit();
}

public interface IEditorWidgetStatusLeft
{
    void RenderStatusLeft();
}

public interface IEditorWidgetStatusCenter
{
    void RenderStatusCenter();
}

public interface IEditorWidgetStatusRight
{
    void RenderStatusRight();
}