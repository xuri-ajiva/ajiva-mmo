using Engine.Client.Renderer.ClientCommon;
using System.Numerics;
using Engine.Client.Audio;
using Engine.Client.Desktop.Platform;
using Engine.Editor.Assets;
using Engine.Editor.Documents;
using Engine.Client.Core.Game;
using Engine.Client.Renderer;
using Engine.Client.Renderer.Instancing;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Renderers;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Hexa.NET.ImGui;

namespace Engine.Editor.Workspace;

/// <summary>
/// Manages the permanent Live World and any open isolated Shadow Worlds (prefab/level editors or previews),
/// rendering the world tab bar + gizmo toolbar above the 3D Scene viewport and switching
/// <see cref="Instanced3dDeferredRenderer"/>.
/// </summary>
public sealed class EditorWorkspace(
    Instanced3dDeferredRenderer renderer,
    ResourceManager loader,
    GpuUploadQueue uploads,
    EditorSelection selection,
    LiveMode live,
    IAudio audio,
    IAssetSource? assetSource = null,
    AssetResources? sharedAssets = null) : IViewportHeader, IDisposable
{
    private readonly List<RenderWorld> _shadowWorlds = [];
    private static readonly u32 SelectionColor = ImGui.ColorConvertFloat4ToU32(new Vector4(1, 0.6f, 0.1f, 1));
    private static readonly u32 ShapeOutlineColor = ImGui.ColorConvertFloat4ToU32(new Vector4(0, 0, 0, 0.7f));

    private readonly EntityMarkers _markers = new();
    private readonly HashSet<EntityId> _outlined = [];
    private i32 _nextUntitled = 1;
    private RenderWorld? _pendingTabSelect;

    /// <summary>The permanent live server-synced world.</summary>
    public RenderWorld LiveWorld { get; } = renderer.ActiveWorld;

    /// <summary>Currently open isolated editor shadow worlds.</summary>
    public IReadOnlyList<RenderWorld> ShadowWorlds => _shadowWorlds;

    /// <summary>The world currently bound to <see cref="Instanced3dDeferredRenderer"/>.</summary>
    public RenderWorld ActiveWorld => renderer.ActiveWorld;

    public EditorSelection Selection => selection;
    public UndoStack Undo { get; } = new();
    public TransformGizmo Gizmo { get; } = new();
    public GravityGun GravityGun { get; } = new();
    public Instanced3dDeferredRenderer Renderer => renderer;

    /// <summary>Optional hook for Shadow World document editors (E3/E4) to supply and edit the selected node's transform.</summary>
    public Func<RenderWorld, string, (Vector3 Position, Quaternion Rotation, Vector3 Scale)?>? TryGetDocumentTransform { get; set; }

    /// <summary>Optional hook called while/after dragging the gizmo on a document node.</summary>
    public Action<RenderWorld, string, Vector3, Quaternion, Vector3, bool>? ApplyDocumentTransform { get; set; }

    /// <summary>What each part of the picture belongs to, for shadow worlds that show a document.</summary>
    public Func<RenderWorld, IDocumentPreview?>? PreviewOf { get; set; }

    /// <summary>The world's bodies while the gravity gun may move them.</summary>
    public Func<RenderWorld, IGravityGunTarget?>? GravityGunTargetOf { get; set; }

    /// <summary>Moves and deletes live entities; null while nothing can.</summary>
    public LiveEntityTools? LiveTools { get; set; }

    /// <summary>Whether live entities are only looked at in the viewport, so that a slip doesn't move or delete one.</summary>
    public bool LiveReadOnly { get; set; } = true;

    /// <summary>What previews read from cooked assets; null without an asset source.</summary>
    public PreviewAssets? Assets { get; } = sharedAssets is null ? null : new PreviewAssets(sharedAssets, loader.Logger);

    /// <summary>The material files in use, shown as they are being edited; null without an asset source.</summary>
    public MaterialLibrary? Materials => field ??= Assets is null ? null : new MaterialLibrary(Assets, sharedAssets!.Previews,
        new MaterialTextures(sharedAssets.Source.Blobs, sharedAssets.Previews, loader.Logger));

    /// <summary>Adds to the toolbar above the viewport what goes with the document a shadow world shows.</summary>
    public Action<RenderWorld>? RenderDocumentToolbar { get; set; }

    /// <summary>Optional hook invoked when an asset is dropped onto the 3D viewport.</summary>
    public Action<RenderWorld, AssetType, string, Vector3>? OnViewportAssetDropped { get; set; }

    /// <summary>Asked before a tab closes. When it says no, it closes the world itself once it may.</summary>
    public Func<RenderWorld, bool>? MayClose { get; set; }

    public event Action<RenderWorld>? ActiveWorldChanged;
    public event Action<RenderWorld>? WorldClosed;

    /// <summary>Switches the viewport to <paramref name="world"/>.</summary>
    public void SelectWorld(RenderWorld world, bool fromTabClick = false)
    {
        if (!fromTabClick) _pendingTabSelect = world;
        if (ReferenceEquals(ActiveWorld, world)) return;
        renderer.SetWorld(world);
        ActiveWorldChanged?.Invoke(world);
    }

    /// <summary>
    /// Creates a new isolated <see cref="RenderWorld"/> sharing the global <see cref="AssetResources"/> GPU cache,
    /// switches to it, and returns it.
    /// </summary>
    /// <param name="preview">Makes what else is drawn in the world as lines.</param>
    public RenderWorld CreateShadowWorld(string? name = null, Func<RenderWorld, IDebugLineSource>? preview = null)
    {
        var label = string.IsNullOrWhiteSpace(name) ? $"Shadow {_nextUntitled++}" : name;
        var ecs = new NClientEcsWorld();
        var scene = new Scene(loader, uploads, assetSource, sharedAssets);
        var camera = new PlayerCamera(new WalkingPlayer()) { CanWalk = false };
        var builder = new UnifiedRenderableInstanceCollectionBuilder(ecs, loader, scene, camera);
        List<IDebugLineSource> lines = [StudioGridLines.Instance];
        var world = new RenderWorld(label, isLive: false, ecs, scene, builder, camera, debugLineSources: lines);
        if (preview is not null) lines.Add(preview(world));
        _shadowWorlds.Add(world);
        SelectWorld(world);
        return world;
    }

    private sealed class StudioGridLines : IDebugLineSource
    {
        public static readonly StudioGridLines Instance = new();
        private static readonly Vector4 GridMajor = new(0.35f, 0.35f, 0.38f, 0.7f);
        private static readonly Vector4 GridMinor = new(0.22f, 0.22f, 0.25f, 0.45f);
        private static readonly Vector4 AxisX = new(0.85f, 0.25f, 0.25f, 0.9f);
        private static readonly Vector4 AxisZ = new(0.25f, 0.50f, 0.90f, 0.9f);

        public void AddLines(DebugLines lines, in CameraViews camera)
        {
            const i32 extent = 20;
            for (var i = -extent; i <= extent; i++)
            {
                if (i == 0) continue;
                var col = i % 5 == 0 ? GridMajor : GridMinor;
                lines.Add(new Vector3(i, 0, -extent), new Vector3(i, 0, extent), col);
                lines.Add(new Vector3(-extent, 0, i), new Vector3(extent, 0, i), col);
            }

            lines.Add(new Vector3(-extent, 0, 0), new Vector3(extent, 0, 0), AxisX);
            lines.Add(new Vector3(0, 0, -extent), new Vector3(0, 0, extent), AxisZ);
        }
    }

    /// <summary>Closes and disposes a shadow world without releasing shared GPU assets still used by other worlds.</summary>
    public void CloseShadowWorld(RenderWorld world)
    {
        if (world.IsLive || !_shadowWorlds.Remove(world)) return;
        if (ReferenceEquals(ActiveWorld, world))
            SelectWorld(LiveWorld);
        WorldClosed?.Invoke(world);
        world.Dispose();
        sharedAssets?.Trim();
    }

    public void RenderHeader()
    {
        live.Update(ActiveWorld.IsLive);
        if (!ImGui.BeginTabBar("##EditorWorlds", ImGuiTabBarFlags.AutoSelectNewTabs | ImGuiTabBarFlags.FittingPolicyScroll))
            return;

        var pending = _pendingTabSelect;
        _pendingTabSelect = null;

        var liveFlags = ReferenceEquals(pending, LiveWorld) ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        if (ImGui.BeginTabItem("Live##world_live", liveFlags))
        {
            if (pending is null && !ReferenceEquals(ActiveWorld, LiveWorld))
                SelectWorld(LiveWorld, fromTabClick: true);
            ImGui.EndTabItem();
        }

        RenderWorld? toClose = null;
        for (var i = 0; i < _shadowWorlds.Count; i++)
        {
            var shadow = _shadowWorlds[i];
            var open = true;
            var flags = ReferenceEquals(pending, shadow) ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
            if (ImGui.BeginTabItem($"{shadow.Name}##world_{i}", ref open, flags))
            {
                if (pending is null && !ReferenceEquals(ActiveWorld, shadow))
                    SelectWorld(shadow, fromTabClick: true);
                ImGui.EndTabItem();
            }

            if (!open) toClose = shadow;
        }

        if (ImGui.TabItemButton("+##new_shadow_world", ImGuiTabItemFlags.Trailing | ImGuiTabItemFlags.NoTooltip))
            CreateShadowWorld();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Open a new isolated Shadow World tab (shares GPU asset cache)");

        ImGui.EndTabBar();

        if (toClose is not null && MayClose?.Invoke(toClose) != false)
            CloseShadowWorld(toClose);

        RenderViewportToolbar();
    }

    private void RenderViewportToolbar()
    {
        var isShadow = !ActiveWorld.IsLive;
        if (!isShadow)
        {
            RenderLiveMode();
            if (live.IsPlaying) return;
        }

        RenderMute();
        ImGui.SameLine();
        ImGui.BeginDisabled(!isShadow && LiveReadOnly);
        if (ImGui.RadioButton("Move (W)", Gizmo.Mode == GizmoMode.Translate)) Gizmo.Mode = GizmoMode.Translate;
        ImGui.SameLine();
        if (ImGui.RadioButton("Rot (E)", Gizmo.Mode == GizmoMode.Rotate)) Gizmo.Mode = GizmoMode.Rotate;
        ImGui.SameLine();
        if (ImGui.RadioButton("Scale (R)", Gizmo.Mode == GizmoMode.Scale)) Gizmo.Mode = GizmoMode.Scale;
        ImGui.SameLine();
        if (ImGui.SmallButton(Gizmo.Space == GizmoSpace.World ? "World" : "Local"))
            Gizmo.Space = Gizmo.Space == GizmoSpace.World ? GizmoSpace.Local : GizmoSpace.World;
        ImGui.SameLine();
        var snap = Gizmo.Snap;
        if (ImGui.Checkbox("Snap", ref snap)) Gizmo.Snap = snap;
        ImGui.EndDisabled();

        if (!isShadow)
        {
            ImGui.SameLine();
            var gun = GravityGun.Enabled;
            if (ImGui.Checkbox("Gravity gun", ref gun)) GravityGun.Enabled = gun;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(GravityGun.Help);
            ImGui.SameLine();
            var readOnly = LiveReadOnly;
            if (ImGui.Checkbox("Read-only selection", ref readOnly)) LiveReadOnly = readOnly;
            ImGui.SetItemTooltip("Off: the gizmo moves the selected entity on its server, and Delete deletes it there.\nThat needs a management connection, and is gone when the level loads again.");
        }
        else RenderDocumentToolbar?.Invoke(ActiveWorld);
    }

    private void RenderLiveMode()
    {
        if (ImGui.RadioButton("Observe", !live.IsPlaying)) live.Observe();
        ImGui.SetItemTooltip("The camera flies on its own, and clicks select. The player stands still.");
        ImGui.SameLine();
        if (ImGui.RadioButton("Play", live.IsPlaying)) live.Play();
        ImGui.SetItemTooltip("Through the player's eyes, on foot: from where the game put it, or else from the camera.");
        ImGui.SameLine();
        if (!live.IsPlaying) return;
        RenderMute();
        ImGui.SameLine();
        ImGui.TextDisabled(live.HasMouse ? $"{MouseCapture.ReleaseKey} frees the mouse" : "Click into the scene to go on");
    }

    private void RenderMute()
    {
        var muted = audio.Muted;
        if (ImGui.Checkbox("Mute", ref muted)) audio.Muted = muted;
        ImGui.SetItemTooltip("All sound of the editor");
    }

    public void RenderOverlay(Vector2 imageMin, Vector2 imageSize, bool isHovered)
    {
        var io = ImGui.GetIO();
        if (isHovered && !ImGui.IsMouseDown(ImGuiMouseButton.Right) && !io.WantTextInput)
        {
            if (ImGui.IsKeyPressed(ImGuiKey.W)) Gizmo.Mode = GizmoMode.Translate;
            else if (ImGui.IsKeyPressed(ImGuiKey.E)) Gizmo.Mode = GizmoMode.Rotate;
            else if (ImGui.IsKeyPressed(ImGuiKey.R)) Gizmo.Mode = GizmoMode.Scale;
        }

        if (io.KeyCtrl && !io.WantTextInput)
        {
            if (ImGui.IsKeyPressed(ImGuiKey.Z)) Undo.Undo();
            else if (ImGui.IsKeyPressed(ImGuiKey.Y)) Undo.Redo();
        }

        var screen = new ViewportProjection(ActiveWorld.Camera.Views.Shown, imageMin, imageSize);
        if (ActiveWorld.IsLive && live.IsPlaying)
        {
            GravityGun.Update(null, screen, false);
            return;
        }

        var preview = PreviewOf?.Invoke(ActiveWorld);
        ImGui.GetWindowDrawList().PushClipRect(imageMin, imageMin + imageSize, true);
        if (preview is not null) DrawShapeMiddles(preview, screen);
        if (ActiveWorld.IsLive) _markers.Draw(ActiveWorld, screen);
        DrawSelectionBox(preview, screen);
        ImGui.GetWindowDrawList().PopClipRect();
        if (ActiveWorld.IsLive)
        {
            if (selection.Kind == SelectionKind.LiveEntity)
            {
                Placement placement;
                bool has;
                using (ActiveWorld.World.Sync.EnterScope())
                    has = ActiveWorld.World.TryGetPlacement(selection.LiveEntity, out placement);

                if (has)
                {
                    var pos = placement.Position;
                    var rot = placement.Rotation;
                    var scale = placement.Scale;
                    var editable = !LiveReadOnly && LiveTools?.CanEdit(selection.LiveEntity) == true;
                    var moved = Gizmo.DrawAndInteract(screen, ref pos, ref rot, ref scale, readOnly: !editable, out _, out var ended);
                    if (moved) LiveTools!.Move(selection.LiveEntity, Gizmo.Mode, pos, rot, scale);
                    if (ended) LiveTools!.EndMove();
                    if (editable && isHovered && !io.WantTextInput && ImGui.IsKeyPressed(ImGuiKey.Delete, false))
                        LiveTools!.Delete(selection.LiveEntity);
                }
            }
        }
        else if (selection.Kind == SelectionKind.DocumentNode &&
                 ReferenceEquals(selection.DocumentWorld, ActiveWorld) &&
                 selection.DocumentNodeId is { } nodeId &&
                 TryGetDocumentTransform?.Invoke(ActiveWorld, nodeId) is var (pos, rot, scale))
        {
            var changed = Gizmo.DrawAndInteract(screen, ref pos, ref rot, ref scale, readOnly: false,
                out _, out var dragEnded);
            if (changed || dragEnded)
                ApplyDocumentTransform?.Invoke(ActiveWorld, nodeId, pos, rot, scale, dragEnded);
        }

        if (!GravityGun.Update(GravityGunTargetOf?.Invoke(ActiveWorld), screen, isHovered && !Gizmo.IsDragging) &&
            isHovered && !Gizmo.IsDragging && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            Pick(preview, screen, ImGui.GetMousePos());

        // Accept asset drops directly onto the 3D viewport (previous ImGui item is the viewport InvisibleButton).
        if (ActiveWorld.IsLive)
        {
            if (EditorDragDrop.TryAccept(AssetType.Prefab, out var droppedPrefab))
                OnViewportAssetDropped?.Invoke(ActiveWorld, AssetType.Prefab, droppedPrefab, RaycastGround(screen));
        }
        else
        {
            if (EditorDragDrop.TryAccept(AssetType.Mesh, out var droppedMesh))
                OnViewportAssetDropped?.Invoke(ActiveWorld, AssetType.Mesh, droppedMesh, RaycastGround(screen));
            else if (EditorDragDrop.TryAccept(AssetType.Prefab, out var droppedPrefab))
                OnViewportAssetDropped?.Invoke(ActiveWorld, AssetType.Prefab, droppedPrefab, RaycastGround(screen));
            else if (EditorDragDrop.TryAccept(AssetType.Level, out var droppedLevel))
                OnViewportAssetDropped?.Invoke(ActiveWorld, AssetType.Level, droppedLevel, RaycastGround(screen));
        }
    }

    /// <summary>Selects what was clicked; what only the editor draws comes before what is behind it.</summary>
    private void Pick(IDocumentPreview? preview, ViewportProjection screen, Vector2 mouse)
    {
        if (preview is not null && PreviewPicking.ShapeAt(preview.Shapes, screen, mouse) is { } shape)
        {
            selection.SelectDocumentNode(ActiveWorld, shape.Node);
            return;
        }

        if (ActiveWorld.IsLive && _markers.At(ActiveWorld, screen, mouse) is var marked && marked != EntityId.Invalid)
        {
            selection.SelectLiveEntity(marked);
            return;
        }

        if (renderer.PixelReadResult is not { ObjectId: > 0 } pick) return;
        var picked = ActiveWorld.EntityDraws.At(pick.ObjectId, pick.InstanceId);
        if (picked == EntityId.Invalid) return;
        if (ActiveWorld.IsLive) selection.SelectLiveEntity(picked);
        else if (preview?.NodeOf(picked) is { } node) selection.SelectDocumentNode(ActiveWorld, node);
    }

    private static void DrawShapeMiddles(IDocumentPreview preview, ViewportProjection screen)
    {
        var draw = ImGui.GetWindowDrawList();
        foreach (var shape in preview.Shapes)
        {
            if (!screen.TryProject(shape.Transform.Position, out var at)) continue;
            var radius = shape.Node == preview.SelectedNode ? 6f : 4f;
            draw.AddCircleFilled(at, radius + 1.5f, ShapeOutlineColor);
            draw.AddCircleFilled(at, radius, ImGui.ColorConvertFloat4ToU32(shape.Color with { W = 0.9f }));
        }
    }

    private void DrawSelectionBox(IDocumentPreview? preview, ViewportProjection screen)
    {
        IEnumerable<EntityId> entities = selection switch
        {
            { Kind: SelectionKind.LiveEntity } when ActiveWorld.IsLive => [selection.LiveEntity],
            { Kind: SelectionKind.DocumentNode, DocumentNodeId: { } node } when ReferenceEquals(selection.DocumentWorld, ActiveWorld) =>
                preview?.EntitiesOf(node) ?? [],
            _ => [],
        };
        _outlined.Clear();
        _outlined.UnionWith(entities);
        if (_outlined.Count == 0 || PreviewPicking.Around(ActiveWorld.EntityDraws, _outlined) is not { } box) return;
        var draw = ImGui.GetWindowDrawList();
        foreach (var (from, to) in box.On(screen)) draw.AddLine(from, to, SelectionColor, 2);
    }

    private static Vector3 RaycastGround(ViewportProjection screen)
    {
        var view = screen.View;
        var dir = screen.RayThrough(ImGui.GetMousePos());
        if (MathF.Abs(dir.Y) > 1e-4f)
        {
            var t = -view.Position.Y / dir.Y;
            if (t > 0.5f && t < 200f)
                return view.Position + dir * t;
        }

        return view.Position + dir * 6f;
    }

    public void Dispose()
    {
        SelectWorld(LiveWorld);
        foreach (var shadow in _shadowWorlds)
            shadow.Dispose();
        _shadowWorlds.Clear();
    }
}
