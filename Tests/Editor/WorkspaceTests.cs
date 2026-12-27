using Engine.Editor.Workspace;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Xunit;

namespace Tests.Editor;

public sealed class WorkspaceTests
{
    [Fact]
    public void UndoStack_executes_undoes_redoes_and_coalesces_drags()
    {
        var value = 0;
        var stack = new UndoStack(maxDepth: 5);

        stack.Push(new DelegateCommand("Set 1", () => value = 1, () => value = 0));
        Assert.Equal(1, value);
        Assert.True(stack.CanUndo);
        Assert.False(stack.CanRedo);

        // Coalesced drag: 3 frames with the same mergeKey become 1 undo entry.
        var dragStart = value;
        stack.Push(new DelegateCommand("Move", () => value = 10, () => value = dragStart, mergeKey: "drag-1"));
        stack.Push(new DelegateCommand("Move", () => value = 20, () => value = dragStart, mergeKey: "drag-1"));
        stack.Push(new DelegateCommand("Move", () => value = 30, () => value = dragStart, mergeKey: "drag-1"));
        Assert.Equal(30, value);
        Assert.Equal(2, stack.UndoCount);

        Assert.True(stack.Undo());
        Assert.Equal(1, value);
        Assert.True(stack.CanRedo);

        Assert.True(stack.Redo());
        Assert.Equal(30, value);

        // New push clears redo stack.
        Assert.True(stack.Undo());
        stack.Push(new DelegateCommand("Set 99", () => value = 99, () => value = 1));
        Assert.False(stack.CanRedo);
        Assert.Equal(99, value);
    }

    [Fact]
    public void EditorSelection_switches_cleanly_between_live_asset_and_none()
    {
        var sel = new EditorSelection();
        var notifications = 0;
        sel.Changed += () => notifications++;

        var ent = new EntityId(42, 1);
        sel.SelectLiveEntity(ent);
        Assert.Equal(SelectionKind.LiveEntity, sel.Kind);
        Assert.Equal(ent, sel.LiveEntity);
        Assert.Equal(1, notifications);

        // Selecting the same entity again does not re-notify.
        sel.SelectLiveEntity(ent);
        Assert.Equal(1, notifications);

        var asset = AssetId.FromKey("props/cube");
        sel.SelectAsset(asset, "props/cube");
        Assert.Equal(SelectionKind.Asset, sel.Kind);
        Assert.Equal(EntityId.Invalid, sel.LiveEntity);
        Assert.Equal(asset, sel.AssetId);
        Assert.Equal(2, notifications);

        sel.Clear();
        Assert.Equal(SelectionKind.None, sel.Kind);
        Assert.Equal(3, notifications);
    }
}
