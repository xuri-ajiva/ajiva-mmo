using System.Numerics;
using System.Text.Json.Nodes;
using Client.Renderer;
using Common.Assets;
using Common.Ecs;
using Common.SpacialPartitioning;

namespace Client.Editor.Documents;

/// <summary>
/// Projects a <see cref="PrefabDocument"/> one-way into an isolated Shadow <see cref="RenderWorld"/>'s ECS so edits
/// appear immediately at full rendering quality without cooking or touching the live server.
/// </summary>
public sealed class PrefabShadowSync
{
    private readonly Dictionary<string, EntityId> _nodeToEntity = [];
    private readonly Dictionary<EntityId, string> _entityToNode = [];

    public string? TryGetNodeId(EntityId entity) => _entityToNode.GetValueOrDefault(entity);

    public void Sync(PrefabDocument doc, RenderWorld shadow)
    {
        var ecs = shadow.World;
        using var sync = ecs.Sync.EnterScope();

        if (ecs.Grid is null)
            ecs.InitGrid(new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1)));

        var aliveIds = new HashSet<string>();
        for (var i = 0; i < doc.Nodes.Count; i++)
        {
            var node = doc.Nodes[i];
            aliveIds.Add(node.Id);
            if (!_nodeToEntity.TryGetValue(node.Id, out var entity) || !ecs.IsAlive(entity))
            {
                entity = ecs.CreateEntity();
                _nodeToEntity[node.Id] = entity;
                _entityToNode[entity] = node.Id;
            }

            var (pos, rot, scale) = doc.ComputeWorldTransform(i);
            ecs.Position.Set(entity, new Position(pos));
            ecs.Rotation.Set(entity, new Rotation(rot));
            ecs.Scale.Set(entity, new Scale { Value = scale });

            if (node.Components.TryGetValue("Renderable", out var rendObj))
            {
                var meshRef = rendObj["Mesh"]?.GetValue<string>() ?? "";
                var matRef = rendObj["Material"]?.GetValue<string>() ?? "";
                ecs.Renderable.Set(entity, new Renderable
                {
                    Mesh = ResolvePreviewAssetId(meshRef),
                    Material = ResolvePreviewAssetId(matRef),
                });
            }
            else if (ecs.Renderable.Has(entity))
            {
                ecs.Renderable.Remove(entity);
            }

            if (node.Components.TryGetValue("PointLight", out var lightObj))
            {
                var color = PrefabDocument.ReadVec3(lightObj["Color"], Vector3.One);
                var intensity = lightObj["Intensity"]?.GetValue<f32>() ?? 10f;
                var radius = lightObj["Radius"]?.GetValue<f32>() ?? 8f;
                ecs.PointLight.Set(entity, new PointLight
                {
                    Color = color,
                    Intensity = intensity,
                    Radius = radius,
                });
            }
            else if (ecs.PointLight.Has(entity))
            {
                ecs.PointLight.Remove(entity);
            }
        }

        // Remove deleted nodes.
        var stale = _nodeToEntity.Keys.Where(id => !aliveIds.Contains(id)).ToList();
        foreach (var id in stale)
        {
            var entity = _nodeToEntity[id];
            _nodeToEntity.Remove(id);
            _entityToNode.Remove(entity);
            if (ecs.IsAlive(entity)) ecs.DeleteEntity(entity);
        }

        shadow.RenderBuilder.RequestReBuild();
    }

    private static AssetId ResolvePreviewAssetId(string reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return default;
        if (reference.Contains('#')) return default; // raw model file ref -> placeholder cube until cooked
        return AssetId.FromKey(reference);
    }
}
