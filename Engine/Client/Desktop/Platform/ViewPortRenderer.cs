using System.Numerics;
using Engine.Client.Core.Game;
using Engine.Client.Renderer;
using Engine.Client.Renderer.Renderers;
using Engine.Common.Core.Systems;
using GlmSharp;
using Hexa.NET.ImGui;

namespace Engine.Client.Desktop.Platform;

/// <summary>Optional header rendered above the 3D viewport inside the Scene window (e.g. editor world tabs and toolbar).</summary>
public interface IViewportHeader
{
    void RenderHeader();

    /// <summary>Called right after the 3D viewport image is submitted, with its screen-space bounds and hover state.</summary>
    void RenderOverlay(Vector2 imageMin, Vector2 imageSize, bool isHovered) { }
}

/// <summary>Draws over the 3D viewport, such as a game's crosshair and score.</summary>
public interface IViewportOverlay
{
    /// <summary>Called in the Scene window, after its image. Draw into the window's draw list.</summary>
    void Draw(UpdateInfo info, Vector2 imageMin, Vector2 imageSize);
}

public class ViewPortRenderer(
    Instanced3dDeferredRenderer renderer,
    IEnumerable<IViewportOverlay> overlays,
    IViewportHeader? header = null,
    MouseCapture? capture = null,
    DebugPanels? panels = null) : IRenderLayer
{
    /// <summary>For the scene without panels: a window of its own, so that the docked one keeps its place.</summary>
    private const ImGuiWindowFlags WholeWindow = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoDocking |
        ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoBringToFrontOnFocus;

    private readonly IViewportOverlay[] _overlays = [.. overlays];

    public void Attach() => renderer.Initiallize();
    public void Detach() => renderer.Teardown();

    public void Update(UpdateInfo info)
    {
    }


    public void Render(UpdateInfo info, RenderTarget target)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0, 0));

        if (!BeginScene())
        {
            ImGui.End();
            ImGui.PopStyleVar();
            return;
        }

        if (header is not null)
        {
            ImGui.PopStyleVar();
            header.RenderHeader();
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0, 0));
        }

        var size = ImGui.GetContentRegionAvail();

        u32 width = (u32)Math.Max(1, size.X), height = (u32)Math.Max(1, size.Y);

        var imageOrigin = ImGui.GetCursorScreenPos();
        var mousePosition = (ImGui.GetMousePos() - imageOrigin) * ImGui.GetWindowDpiScale();

        renderer.PixelReadRequest = new uvec2(Math.Clamp((u32)Math.Max(0, mousePosition.X), 0, width - 1),
            Math.Clamp((u32)Math.Max(0, mousePosition.Y), 0, height - 1));

        if (renderer.Render(info, target, width, height, _isSceneViewHovered || capture is { Captured: true }) is { } colorOutput)
        {
            unsafe
            {
                ImGui.Image(new ImTextureRef(texId: colorOutput.View.ImGuiId), new Vector2(width, height));
            }

            // Capture mouse clicks/drags over the 3D viewport so dragging gizmo handles does not drag the ImGui window.
            ImGui.SetCursorScreenPos(imageOrigin);
            ImGui.InvisibleButton("##viewport_canvas", new Vector2(width, height),
                ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight | ImGuiButtonFlags.MouseButtonMiddle);
            _isSceneViewHovered = ImGui.IsItemHovered();
            if (capture is not null && ImGui.IsItemClicked()) capture.Captured = true;

            header?.RenderOverlay(imageOrigin, new Vector2(width, height), _isSceneViewHovered);
            foreach (var overlay in _overlays) overlay.Draw(info, imageOrigin, new Vector2(width, height));
        }

        ImGui.End();
        ImGui.PopStyleVar();
    }

    private bool BeginScene()
    {
        if (panels is not { Shown: false }) return ImGui.Begin("Scene");
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos);
        ImGui.SetNextWindowSize(viewport.Size);
        ImGui.SetNextWindowViewport(viewport.ID);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0);
        var open = ImGui.Begin("##WholeScene", WholeWindow);
        ImGui.PopStyleVar();
        return open;
    }

    public ref bool Enabled => ref _enabled;
    private bool _enabled = true;
    private bool _isSceneViewHovered;
}