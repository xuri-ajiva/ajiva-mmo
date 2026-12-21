using System.Numerics;
using System.Text.Json.Nodes;
using Client.Editor.Assets;
using Client.Renderer;
using Client.Renderer.PbrRenderer;
using Common.Ecs;
using Common.Physics;
using Common.SpacialPartitioning;

namespace Client.Editor.Documents;

/// <summary>
/// Projects a <see cref="LevelDocument"/> one-way into a Shadow <see cref="RenderWorld"/> and draws debug wireframes
/// for triggers, mood zones, probes, and lights.
/// </summary>
public sealed class LevelShadowSync : IDebugLineSource
{
    private readonly Dictionary<string, EntityId> _nodeToEntity = [];
    private readonly Dictionary<EntityId, string> _entityToNode = [];
    private readonly List<(RigidTransform Transform, Vector3 HalfExtents, Vector4 Color)> _overlays = [];

    public string? TryGetNodeId(EntityId entity) => _entityToNode.GetValueOrDefault(entity);

    public void Sync(LevelDocument doc, RenderWorld shadow)
    {
        var ecs = shadow.World;
        using var sync = ecs.Sync.EnterScope();

        if (ecs.Grid is null)
            ecs.InitGrid(new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1)));

        _overlays.Clear();
        var alive = new HashSet<string>();
        SyncList(doc, doc.Nodes, Vector3.Zero, Quaternion.Identity, Vector3.One, ecs, alive);

        var stale = _nodeToEntity.Keys.Where(id => !alive.Contains(id)).ToList();
        foreach (var id in stale)
        {
            var e = _nodeToEntity[id];
            _nodeToEntity.Remove(id);
            _entityToNode.Remove(e);
            if (ecs.IsAlive(e)) ecs.DeleteEntity(e);
        }

        shadow.RenderBuilder.RequestReBuild();
    }

    private void SyncList(LevelDocument doc, List<LevelNode> nodes, Vector3 parentPos, Quaternion parentRot, Vector3 parentScale,
        NClientEcsWorld ecs, HashSet<string> alive)
    {
        foreach (var node in nodes)
        {
            var worldPos = parentPos + Vector3.Transform(node.Position * parentScale, parentRot);
            var worldRot = Quaternion.Normalize(parentRot * node.Rotation);
            var worldScale = parentScale * node.Scale;

            var hasVisual = !string.IsNullOrEmpty(node.Mesh) || !string.IsNullOrEmpty(node.Model) || !string.IsNullOrEmpty(node.Prefab);
            var hasLight = node.Extras.TryGetValue("light", out var lightNode) && lightNode is JsonObject;

            if (hasVisual || hasLight)
            {
                alive.Add(node.Id);
                if (!_nodeToEntity.TryGetValue(node.Id, out var entity) || !ecs.IsAlive(entity))
                {
                    entity = ecs.CreateEntity();
                    _nodeToEntity[node.Id] = entity;
                    _entityToNode[entity] = node.Id;
                }

                ecs.Position.Set(entity, new Position(worldPos));
                ecs.Rotation.Set(entity, new Rotation(worldRot));
                ecs.Scale.Set(entity, new Scale { Value = worldScale });

                if (hasVisual)
                {
                    ecs.Renderable.Set(entity, new Renderable
                    {
                        Mesh = AssetPreviewResolver.Resolve(node.Mesh ?? node.Model, doc.FilePath, doc.Assets),
                        Material = AssetPreviewResolver.Resolve(node.Material, doc.FilePath, doc.Assets),
                    });
                }
                else if (ecs.Renderable.Has(entity))
                {
                    ecs.Renderable.Remove(entity);
                }

                if (hasLight && lightNode is JsonObject lObj)
                {
                    ecs.PointLight.Set(entity, new PointLight
                    {
                        Color = PrefabDocument.ReadVec3(lObj["color"], Vector3.One),
                        Intensity = lObj["intensity"]?.GetValue<f32>() ?? 10f,
                        Radius = lObj["radius"]?.GetValue<f32>() ?? 8f,
                    });
                    _overlays.Add((new RigidTransform(worldPos, worldRot), new Vector3(0.4f), new Vector4(1f, 0.9f, 0.2f, 0.9f)));
                }
                else if (ecs.PointLight.Has(entity))
                {
                    ecs.PointLight.Remove(entity);
                }
            }

            if (node.Extras.TryGetValue("trigger", out var trigNode) && trigNode is JsonObject trigObj)
            {
                var size = PrefabDocument.ReadVec3(trigObj["size"], Vector3.One) * 0.5f;
                var isDelete = trigObj["delete"]?.GetValue<bool>() == true;
                var color = isDelete ? new Vector4(1f, 0.25f, 0.25f, 0.85f) : new Vector4(0.25f, 0.9f, 1f, 0.85f);
                _overlays.Add((new RigidTransform(worldPos, worldRot), size, color));
            }

            if (node.Extras.TryGetValue("zone", out var zoneNode) && zoneNode is JsonObject zoneObj)
            {
                var size = PrefabDocument.ReadVec3(zoneObj["size"], Vector3.One) * 0.5f;
                _overlays.Add((new RigidTransform(worldPos, worldRot), size, new Vector4(1f, 0.6f, 0.15f, 0.85f)));
            }

            if (node.Extras.TryGetValue("probe", out var probeNode) && probeNode is JsonObject probeObj)
            {
                var size = PrefabDocument.ReadVec3(probeObj["boxSize"], new Vector3(4)) * 0.5f;
                _overlays.Add((new RigidTransform(worldPos, worldRot), size, new Vector4(0.75f, 0.35f, 1f, 0.85f)));
            }

            SyncList(doc, node.Children, worldPos, worldRot, worldScale, ecs, alive);
        }
    }

    public void AddLines(DebugLines lines, in CameraViews camera)
    {
        var around = camera.Shown.Position;
        foreach (var (xf, half, color) in _overlays)
            lines.AddVolume(xf, half, around, 200f, color);
    }
}
