using Common.Assets;
using Common.Ecs;

namespace Client.Editor.Documents;

/// <summary>
/// The entities that show a document's nodes in a shadow world. An update hands the same entities to the same nodes
/// again and only touches components that differ, so dragging one node doesn't make the renderer build everything anew.
/// </summary>
/// <remarks>An update is <see cref="Begin"/>, <see cref="Take"/> for every entity there should be, <see cref="End"/>.</remarks>
internal sealed class PreviewEntities(EcsWorld world)
{
    private readonly Dictionary<string, NodeEntities> _nodes = [];
    private readonly Dictionary<EntityId, (string Node, IReadOnlyList<PrefabComponent> Components)> _entities = [];

    public string? NodeOf(EntityId entity) => _entities.TryGetValue(entity, out var known) ? known.Node : null;

    public IReadOnlyList<EntityId> Of(string node) => _nodes.TryGetValue(node, out var entities) ? entities.All : [];

    public void Begin()
    {
        foreach (var node in _nodes.Values) node.Taken = 0;
    }

    /// <summary>The node's next entity, with exactly <paramref name="components"/> besides its place, which stays as it was.</summary>
    public EntityId Take(string node, IReadOnlyList<PrefabComponent> components)
    {
        if (!_nodes.TryGetValue(node, out var entities)) _nodes[node] = entities = new NodeEntities();
        if (entities.Taken == entities.All.Count)
        {
            var created = world.CreateEntity();
            entities.All.Add(created);
            _entities[created] = (node, []);
        }

        var entity = entities.All[entities.Taken++];
        var before = _entities[entity].Components;
        if (ReferenceEquals(before, components)) return entity;
        _entities[entity] = (node, components);

        foreach (var old in before)
        {
            if (components.Any(component => component.Type == old.Type)) continue;
            if (ComponentTypes.Find(old.Type) is { } type) world.FindStore(type)?.Remove(entity);
        }

        PrefabSpawner.SetComponents(world, entity,
            [.. components.Where(component => !before.Any(old => old.Type == component.Type && old.Data.AsSpan().SequenceEqual(component.Data)))]);
        return entity;
    }

    /// <summary>Deletes what wasn't taken since <see cref="Begin"/>.</summary>
    public void End()
    {
        foreach (var (node, entities) in _nodes)
        {
            for (var i = entities.Taken; i < entities.All.Count; i++) Delete(entities.All[i]);
            entities.All.RemoveRange(entities.Taken, entities.All.Count - entities.Taken);
            if (entities.Taken == 0) _nodes.Remove(node);
        }
    }

    /// <summary>Deletes everything, so the next update starts from what the document says.</summary>
    public void Clear()
    {
        foreach (var entity in _entities.Keys.ToArray()) Delete(entity);
        _nodes.Clear();
    }

    private void Delete(EntityId entity)
    {
        _entities.Remove(entity);
        if (world.IsAlive(entity)) world.DeleteEntity(entity);
    }

    private sealed class NodeEntities
    {
        public readonly List<EntityId> All = [];
        public i32 Taken;
    }
}
