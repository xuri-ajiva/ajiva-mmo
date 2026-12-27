using Engine.Client.Renderer;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;

namespace Engine.Editor.Workspace;

public enum SelectionKind : u8
{
    None,
    LiveEntity,
    DocumentNode,
    Asset,
}

/// <summary>
/// Shared editor-wide selection state read and updated by Viewport picking, Scene Tree, Inspector, and Asset Browser.
/// </summary>
public sealed class EditorSelection
{
    public SelectionKind Kind { get; private set; } = SelectionKind.None;
    public EntityId LiveEntity { get; private set; } = EntityId.Invalid;
    public RenderWorld? DocumentWorld { get; private set; }
    public string? DocumentNodeId { get; private set; }
    public AssetId AssetId { get; private set; }
    public string? AssetKey { get; private set; }

    public event Action? Changed;

    public void SelectLiveEntity(EntityId entity)
    {
        if (entity == EntityId.Invalid)
        {
            Clear();
            return;
        }

        if (Kind == SelectionKind.LiveEntity && LiveEntity == entity) return;
        Kind = SelectionKind.LiveEntity;
        LiveEntity = entity;
        DocumentWorld = null;
        DocumentNodeId = null;
        AssetId = default;
        AssetKey = null;
        Changed?.Invoke();
    }

    public void SelectDocumentNode(RenderWorld world, string nodeId)
    {
        if (Kind == SelectionKind.DocumentNode && ReferenceEquals(DocumentWorld, world) && DocumentNodeId == nodeId)
            return;
        Kind = SelectionKind.DocumentNode;
        LiveEntity = EntityId.Invalid;
        DocumentWorld = world;
        DocumentNodeId = nodeId;
        AssetId = default;
        AssetKey = null;
        Changed?.Invoke();
    }

    public void SelectAsset(AssetId assetId, string? key = null)
    {
        if (Kind == SelectionKind.Asset && AssetId == assetId && AssetKey == key) return;
        Kind = SelectionKind.Asset;
        LiveEntity = EntityId.Invalid;
        DocumentWorld = null;
        DocumentNodeId = null;
        AssetId = assetId;
        AssetKey = key;
        Changed?.Invoke();
    }

    public void Clear()
    {
        if (Kind == SelectionKind.None) return;
        Kind = SelectionKind.None;
        LiveEntity = EntityId.Invalid;
        DocumentWorld = null;
        DocumentNodeId = null;
        AssetId = default;
        AssetKey = null;
        Changed?.Invoke();
    }
}
