using System.Numerics;
using System.Text;
using Common.Assets;
using Hexa.NET.ImGui;

namespace Client.Editor.Assets;

/// <summary>
/// Typed ImGui drag-and-drop payloads for editor assets, with target filtering, visual drop-target highlighting, and
/// Catalog pre-filtering requests from Inspector browse buttons.
/// </summary>
public static class EditorDragDrop
{
    public const string PayloadMesh = "AJIVA_MESH";
    public const string PayloadMaterial = "AJIVA_MATERIAL";
    public const string PayloadTexture = "AJIVA_TEXTURE";
    public const string PayloadPrefab = "AJIVA_PREFAB";
    public const string PayloadLevel = "AJIVA_LEVEL";
    public const string PayloadAnimation = "AJIVA_ANIMATION";

    /// <summary>Asset type currently being dragged, or <see cref="AssetType.None"/> when no drag is active.</summary>
    public static AssetType ActiveDragType { get; private set; } = AssetType.None;

    /// <summary>Set when an Inspector browse (<c>...</c>) button asks the Asset Browser to switch to Catalog and filter by type.</summary>
    public static AssetType? PendingCatalogFilter { get; set; }

    public static string PayloadFor(AssetType type) => type switch
    {
        AssetType.Mesh => PayloadMesh,
        AssetType.Material => PayloadMaterial,
        AssetType.Texture => PayloadTexture,
        AssetType.Prefab => PayloadPrefab,
        AssetType.Level => PayloadLevel,
        AssetType.SkeletalAnimation => PayloadAnimation,
        _ => PayloadMesh,
    };

    /// <summary>Starts a typed drag-and-drop source on the previous ImGui item.</summary>
    public static bool BeginSource(AssetType type, string reference, string displayLabel)
    {
        if (!ImGui.BeginDragDropSource()) return false;
        ActiveDragType = type;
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

    /// <summary>Clears <see cref="ActiveDragType"/> once ImGui is no longer dragging a payload.</summary>
    public static void UpdateFrame()
    {
        if (!ImGui.IsMouseDragging(ImGuiMouseButton.Left) && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            ActiveDragType = AssetType.None;
    }

    /// <summary>
    /// Draws a green highlight border around the previous item if the user is dragging an asset of
    /// <paramref name="expected"/>, and returns true with <paramref name="droppedRef"/> when dropped.
    /// </summary>
    public static bool TryAccept(AssetType expected, out string droppedRef)
    {
        droppedRef = "";
        if (ActiveDragType == expected && expected != AssetType.None)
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
            if (!payload.IsNull && payload.Data != null && payload.DataSize > 0)
            {
                droppedRef = Encoding.UTF8.GetString((byte*)payload.Data, payload.DataSize);
                accepted = true;
            }
        }

        ImGui.EndDragDropTarget();
        return accepted;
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
        return AssetType.Mesh;
    }
}
