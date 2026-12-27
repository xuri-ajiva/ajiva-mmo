using Engine.Common.Core.Ecs;

namespace Engine.Editor.Documents;

/// <summary>What a document's nodes look like in its shadow world, for picking and for showing what is selected.</summary>
public interface IDocumentPreview
{
    /// <summary>Its shapes are drawn brighter.</summary>
    string? SelectedNode { get; set; }

    /// <summary>What nodes have besides entities.</summary>
    IReadOnlyList<PreviewShape> Shapes { get; }

    string? NodeOf(EntityId entity);
    IReadOnlyList<EntityId> EntitiesOf(string node);

    /// <summary>Why a node can't be shown or wouldn't cook, or null.</summary>
    string? ProblemOf(string node);
}
