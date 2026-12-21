using System.Numerics;
using System.Text.Json.Nodes;
using Client.Editor.Assets;
using Client.Renderer;
using Client.Renderer.PbrRenderer;
using Common.Assets;
using Common.Ecs;
using Common.Physics;
using Common.SpacialPartitioning;

namespace Client.Editor.Documents;

/// <summary>
/// Projects a <see cref="PrefabDocument"/> one-way into an isolated Shadow <see cref="RenderWorld"/>'s ECS so edits
/// appear immediately at full rendering quality without cooking or touching the live server, and draws live collider
/// wireframes for any <see cref="RigidBody"/> components.
/// </summary>
public sealed class PrefabShadowSync : IDebugLineSource
{
    private static readonly Vector4 StaticColor = new(0.35f, 0.70f, 1.0f, 0.9f);
    private static readonly Vector4 DynamicColor = new(1.0f, 0.85f, 0.25f, 0.9f);
    private static readonly Vector4 KinematicColor = new(1.0f, 0.55f, 0.15f, 0.9f);

    private readonly Dictionary<string, EntityId> _nodeToEntity = [];
    private readonly Dictionary<EntityId, string> _entityToNode = [];
    private readonly List<(Shape Shape, RigidTransform Transform, Vector4 Color)> _colliders = [];

    public string? TryGetNodeId(EntityId entity) => _entityToNode.GetValueOrDefault(entity);

    public void Sync(PrefabDocument doc, RenderWorld shadow, Func<AssetId, bool>? catalogContains = null)
    {
        var ecs = shadow.World;
        using var sync = ecs.Sync.EnterScope();

        if (ecs.Grid is null)
            ecs.InitGrid(new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1)));

        _colliders.Clear();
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
                var docPath = doc.FilePath ?? Path.Combine(Client.Editor.Workspace.EditorPaths.FindResourcesRoot(), "Props", "unsaved.prefab.json");
                ecs.Renderable.Set(entity, new Renderable
                {
                    Mesh = AssetPreviewResolver.Resolve(meshRef, docPath, catalogContains: catalogContains),
                    Material = AssetPreviewResolver.Resolve(matRef, docPath, catalogContains: catalogContains),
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

            if (node.Components.TryGetValue("RigidBody", out var rbObj))
                AddColliderPreview(rbObj, pos, rot, scale);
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

    private void AddColliderPreview(JsonObject rbObj, Vector3 pos, Quaternion rot, Vector3 scale)
    {
        var typeName = rbObj["Type"]?.GetValue<string>() ?? "Dynamic";
        var shapeName = rbObj["Shape"]?.GetValue<string>() ?? "Box";
        var size = PrefabDocument.ReadVec3(rbObj["Size"], new Vector3(0.5f));
        var absScale = Vector3.Abs(scale);

        Shape? shape = shapeName.ToLowerInvariant() switch
        {
            "sphere" => new SphereShape(MathF.Max(0.05f, MathF.Abs(size.X) * MathF.Max(absScale.X, MathF.Max(absScale.Y, absScale.Z)))),
            "capsule" => new CapsuleShape(MathF.Max(0.01f, MathF.Abs(size.Y) * absScale.Y),
                MathF.Max(0.05f, MathF.Abs(size.X) * MathF.Max(absScale.X, absScale.Z))),
            "box" => ConvexHull.Box(Vector3.Max(new Vector3(0.05f), Vector3.Abs(size) * absScale)),
            _ => null,
        };
        if (shape is null) return;

        var color = typeName.ToLowerInvariant() switch
        {
            "static" => StaticColor,
            "kinematic" => KinematicColor,
            _ => DynamicColor,
        };
        _colliders.Add((shape, new RigidTransform(pos, rot), color));
    }

    public void AddLines(DebugLines lines, in CameraViews camera)
    {
        var around = camera.Shown.Position;
        var near = new Aabb(around - new Vector3(200), around + new Vector3(200));
        foreach (var (shape, xf, color) in _colliders)
            lines.Add(shape, xf, near, color);
    }
}
