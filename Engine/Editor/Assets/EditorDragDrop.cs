using System.Numerics;
using System.Text;
using Engine.Common.Core.Assets;
using Hexa.NET.ImGui;

namespace Engine.Editor.Assets;

/// <summary>
/// Typed ImGui drag-and-drop payloads for editor assets, with target filtering, visual drop-target highlighting, and
/// Catalog pre-filtering requests from Inspector browse buttons.
/// </summary>
public static class EditorDragDrop
{
    public const string PayloadMesh = "AJIVA_MESH";
    public const string PayloadModel = "AJIVA_MODEL";
    public const string PayloadMaterial = "AJIVA_MATERIAL";
    public const string PayloadTexture = "AJIVA_TEXTURE";
    public const string PayloadPrefab = "AJIVA_PREFAB";
    public const string PayloadLevel = "AJIVA_LEVEL";
    public const string PayloadAnimation = "AJIVA_ANIMATION";
    public const string PayloadSound = "AJIVA_SOUND";

    /// <summary>Asset type currently being dragged, or <see cref="AssetType.None"/> when no drag is active.</summary>
    public static AssetType ActiveDragType { get; private set; } = AssetType.None;

    /// <summary>True when dragging a raw 3D model container (<c>.obj</c>, <c>.glb</c>, <c>.gltf</c>, <c>.fbx</c>) that holds meshes and materials.</summary>
    public static bool ActiveDragIsModel { get; private set; }

    /// <summary>Set when an Inspector browse (<c>...</c>) button asks the Asset Browser to switch to Catalog and filter by type.</summary>
    public static AssetType? PendingCatalogFilter { get; set; }

    /// <summary>
    /// Set when a raw model file (<c>.obj</c>, <c>.glb</c>, <c>.gltf</c>, <c>.fbx</c>) is dropped onto a Mesh or
    /// Material field so <see cref="Documents.ModelPartPicker"/> can prompt the user to choose a sub-mesh or material.
    /// </summary>
    public static ModelPickRequest? PendingModelPick { get; set; }

    public sealed record ModelPickRequest(
        string ModelReference,
        AssetType TargetType,
        string? DocumentFilePath,
        string? DefaultDirectory,
        Action<string> OnSelected,
        Action<string>? OnAutoMaterial = null);

    public static string PayloadFor(AssetType type) => type switch
    {
        AssetType.Mesh => PayloadMesh,
        AssetType.Material => PayloadMaterial,
        AssetType.Texture => PayloadTexture,
        AssetType.Prefab => PayloadPrefab,
        AssetType.Level => PayloadLevel,
        AssetType.SkeletalAnimation => PayloadAnimation,
        AssetType.Sound => PayloadSound,
        _ => PayloadMesh,
    };

    /// <summary>Starts a typed drag-and-drop source on the previous ImGui item.</summary>
    public static bool BeginSource(AssetType type, string reference, string displayLabel)
    {
        if (!ImGui.BeginDragDropSource()) return false;
        ActiveDragType = type;
        ActiveDragIsModel = false;
        var payloadType = PayloadFor(type);
        var bytes = Encoding.UTF8.GetBytes(reference);
        unsafe
        {
            fixed (byte* ptr = bytes)
                ImGui.SetDragDropPayload(payloadType, ptr, (nuint)bytes.Length);
        }

        ImGui.Text($"[{type}] {displayLabel}");
        ImGui.EndDragDropSource();
        return true;
    }

    /// <summary>Starts a drag-and-drop source for a raw 3D model file that can supply meshes or materials.</summary>
    public static bool BeginModelSource(string reference, string displayLabel)
    {
        if (!ImGui.BeginDragDropSource()) return false;
        ActiveDragType = AssetType.Mesh;
        ActiveDragIsModel = true;
        var bytes = Encoding.UTF8.GetBytes(reference);
        unsafe
        {
            fixed (byte* ptr = bytes)
                ImGui.SetDragDropPayload(PayloadModel, ptr, (nuint)bytes.Length);
        }

        ImGui.Text($"[3D Model] {displayLabel}");
        ImGui.EndDragDropSource();
        return true;
    }

    /// <summary>Clears <see cref="ActiveDragType"/> once ImGui is no longer dragging a payload.</summary>
    public static void UpdateFrame()
    {
        if (!ImGui.IsMouseDragging(ImGuiMouseButton.Left) && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            ActiveDragType = AssetType.None;
            ActiveDragIsModel = false;
        }
    }

    /// <summary>
    /// Draws a green highlight border around the previous item if the user is dragging an asset of
    /// <paramref name="expected"/> (or a raw 3D model for Mesh/Material fields), and returns true with
    /// <paramref name="droppedRef"/> when dropped.
    /// </summary>
    public static bool TryAccept(AssetType expected, out string droppedRef)
    {
        droppedRef = "";
        var acceptsModel = expected is AssetType.Mesh or AssetType.Material;
        var matchesDrag = (ActiveDragType == expected && expected != AssetType.None) || (acceptsModel && ActiveDragIsModel);
        if (matchesDrag)
        {
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            ImGui.GetWindowDrawList().AddRect(min - new Vector2(1), max + new Vector2(1),
                ImGui.ColorConvertFloat4ToU32(new Vector4(0.25f, 0.95f, 0.45f, 0.95f)), 2f, ImDrawFlags.None, 2f);
        }

        if (!ImGui.BeginDragDropTarget()) return false;
        var accepted = false;
        unsafe
        {
            var payload = ImGui.AcceptDragDropPayload(PayloadFor(expected));
            if (payload.IsNull && acceptsModel)
                payload = ImGui.AcceptDragDropPayload(PayloadModel);
            if (!payload.IsNull && payload.Data != null && payload.DataSize > 0)
            {
                droppedRef = Encoding.UTF8.GetString((byte*)payload.Data, payload.DataSize);
                accepted = true;
            }
        }

        ImGui.EndDragDropTarget();
        return accepted;
    }

    /// <summary>As <see cref="TryAccept"/>, for the full path of a project file; assets of the catalog have none.</summary>
    public static bool TryAcceptFile(out string path, params ReadOnlySpan<AssetType> types)
    {
        path = "";
        foreach (var type in types)
        {
            if (!TryAccept(type, out var dropped) || AssetPreviewResolver.TryParseDirectId(dropped, out _)) continue;
            path = Path.GetFullPath(Path.Combine(Workspace.EditorPaths.FindContentRoot(), dropped));
            return true;
        }

        return false;
    }

    /// <summary>Infers the expected <see cref="AssetType"/> from an ECS component field name.</summary>
    public static AssetType InferTypeFromFieldName(string fieldName)
    {
        if (fieldName.Contains("Mesh", StringComparison.OrdinalIgnoreCase)) return AssetType.Mesh;
        if (fieldName.Contains("Material", StringComparison.OrdinalIgnoreCase)) return AssetType.Material;
        if (fieldName.Contains("Texture", StringComparison.OrdinalIgnoreCase)) return AssetType.Texture;
        if (fieldName.Contains("Prefab", StringComparison.OrdinalIgnoreCase)) return AssetType.Prefab;
        if (fieldName.Contains("Clip", StringComparison.OrdinalIgnoreCase) ||
            fieldName.Contains("Anim", StringComparison.OrdinalIgnoreCase)) return AssetType.SkeletalAnimation;
        if (fieldName.Contains("Level", StringComparison.OrdinalIgnoreCase)) return AssetType.Level;
        if (fieldName.Contains("Sound", StringComparison.OrdinalIgnoreCase)) return AssetType.Sound;
        return AssetType.Mesh;
    }
}
