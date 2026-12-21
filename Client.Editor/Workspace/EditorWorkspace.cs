using Client.Desktop.Platform;
using Client.Renderer;
using Client.Renderer.Instancing;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Renderers;
using Client.Renderer.Resources;
using Client.WebGpu;
using Common.Assets;
using Common.Ecs;
using Hexa.NET.ImGui;

namespace Client.Editor.Workspace;

/// <summary>
/// Manages the permanent Live World and any open isolated Shadow Worlds (prefab/level editors or previews),
/// rendering the world tab bar above the 3D Scene viewport and switching <see cref="Instanced3dDeferredRenderer"/>.
/// </summary>
public sealed class EditorWorkspace(
    Instanced3dDeferredRenderer renderer,
    ResourceManager loader,
    GpuUploadQueue uploads,
    IAssetSource? assetSource = null,
    AssetResources? sharedAssets = null) : IViewportHeader, IDisposable
{
    private readonly List<RenderWorld> _shadowWorlds = [];
    private i32 _nextUntitled = 1;

    /// <summary>The permanent live server-synced world.</summary>
    public RenderWorld LiveWorld { get; } = renderer.ActiveWorld;

    /// <summary>Currently open isolated editor shadow worlds.</summary>
    public IReadOnlyList<RenderWorld> ShadowWorlds => _shadowWorlds;

    /// <summary>The world currently bound to <see cref="Instanced3dDeferredRenderer"/>.</summary>
    public RenderWorld ActiveWorld => renderer.ActiveWorld;

    public event Action<RenderWorld>? ActiveWorldChanged;

    /// <summary>Switches the viewport to <paramref name="world"/>.</summary>
    public void SelectWorld(RenderWorld world)
    {
        if (ReferenceEquals(ActiveWorld, world)) return;
        renderer.SetWorld(world);
        ActiveWorldChanged?.Invoke(world);
    }

    /// <summary>
    /// Creates a new isolated <see cref="RenderWorld"/> sharing the global <see cref="AssetResources"/> GPU cache,
    /// switches to it, and returns it.
    /// </summary>
    public RenderWorld CreateShadowWorld(string? name = null, bool loadStudioFloor = true)
    {
        var label = string.IsNullOrWhiteSpace(name) ? $"Shadow {_nextUntitled++}" : name;
        var ecs = new NClientEcsWorld();
        var scene = new Scene(loader, uploads, assetSource, sharedAssets);
        if (loadStudioFloor) scene.LoadProceduralLevel();
        var camera = new FreeCamera();
        var builder = new UnifiedRenderableInstanceCollectionBuilder(ecs, loader, scene, camera);
        var world = new RenderWorld(label, isLive: false, ecs, scene, builder, camera);
        _shadowWorlds.Add(world);
        SelectWorld(world);
        return world;
    }

    /// <summary>Closes and disposes a shadow world without releasing shared GPU assets still used by other worlds.</summary>
    public void CloseShadowWorld(RenderWorld world)
    {
        if (world.IsLive || !_shadowWorlds.Remove(world)) return;
        if (ReferenceEquals(ActiveWorld, world))
            SelectWorld(LiveWorld);
        world.Dispose();
        sharedAssets?.Trim();
    }

    public void RenderHeader()
    {
        if (!ImGui.BeginTabBar("##EditorWorlds", ImGuiTabBarFlags.AutoSelectNewTabs | ImGuiTabBarFlags.FittingPolicyScroll))
            return;

        var liveFlags = ReferenceEquals(ActiveWorld, LiveWorld) ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        if (ImGui.BeginTabItem("Live##world_live", liveFlags))
        {
            if (!ReferenceEquals(ActiveWorld, LiveWorld)) SelectWorld(LiveWorld);
            ImGui.EndTabItem();
        }

        RenderWorld? toClose = null;
        for (var i = 0; i < _shadowWorlds.Count; i++)
        {
            var shadow = _shadowWorlds[i];
            var open = true;
            var flags = ReferenceEquals(ActiveWorld, shadow) ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
            if (ImGui.BeginTabItem($"{shadow.Name}##world_{i}", ref open, flags))
            {
                if (!ReferenceEquals(ActiveWorld, shadow)) SelectWorld(shadow);
                ImGui.EndTabItem();
            }

            if (!open) toClose = shadow;
        }

        if (ImGui.TabItemButton("+##new_shadow_world", ImGuiTabItemFlags.Trailing | ImGuiTabItemFlags.NoTooltip))
            CreateShadowWorld();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Open a new isolated Shadow World tab (shares GPU asset cache)");

        ImGui.EndTabBar();

        if (toClose is not null)
            CloseShadowWorld(toClose);
    }

    public void Dispose()
    {
        SelectWorld(LiveWorld);
        foreach (var shadow in _shadowWorlds)
            shadow.Dispose();
        _shadowWorlds.Clear();
    }
}
