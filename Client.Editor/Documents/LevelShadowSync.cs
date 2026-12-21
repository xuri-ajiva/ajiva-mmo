using System.Numerics;
using System.Text.Json.Nodes;
using Client.Editor.Assets;
using Client.Renderer;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Renderers;
using Common.Assets;
using Common.Ecs;
using Common.Physics;
using Common.SpacialPartitioning;

namespace Client.Editor.Documents;

/// <summary>
/// Projects a <see cref="LevelDocument"/> one-way into a Shadow <see cref="RenderWorld"/>: loads referenced multi-mesh
/// models into <see cref="Scene"/>, expands referenced <c>*.prefab.json</c> hierarchies into shadow ECS entities,
/// applies live <c>environment</c> settings to the renderer, and draws debug wireframes for triggers, mood zones,
/// probes, and lights.
/// </summary>
public sealed class LevelShadowSync : IDebugLineSource
{
    private readonly Dictionary<string, List<EntityId>> _nodeToEntities = [];
    private readonly Dictionary<EntityId, string> _entityToNode = [];
    private readonly Dictionary<string, (DateTime WriteUtc, PrefabDocument Doc)> _prefabCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(RigidTransform Transform, Vector3 HalfExtents, Vector4 Color)> _overlays = [];
    private string? _loadedModelPrefix;

    public string? TryGetNodeId(EntityId entity) => _entityToNode.GetValueOrDefault(entity);

    public void Sync(LevelDocument doc, RenderWorld shadow, Instanced3dDeferredRenderer? renderer = null,
        Func<AssetId, bool>? catalogContains = null)
    {
        var ecs = shadow.World;
        using var sync = ecs.Sync.EnterScope();

        if (ecs.Grid is null)
            ecs.InitGrid(new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1)));

        // Rebuild shadow ECS entities cleanly so expanded prefab children always match current aliases & transforms.
        foreach (var list in _nodeToEntities.Values)
            foreach (var e in list)
                if (ecs.IsAlive(e)) ecs.DeleteEntity(e);
        _nodeToEntities.Clear();
        _entityToNode.Clear();
        _overlays.Clear();

        string? primaryModelPrefix = null;
        SyncList(doc, doc.Nodes, Vector3.Zero, Quaternion.Identity, Vector3.One, ecs, ref primaryModelPrefix, catalogContains);

        if (!string.Equals(primaryModelPrefix, _loadedModelPrefix, StringComparison.OrdinalIgnoreCase))
        {
            _loadedModelPrefix = primaryModelPrefix;
            if (primaryModelPrefix is not null)
                shadow.Scene.LoadLevel(primaryModelPrefix);
            else
                shadow.Scene.UnloadLevel();
        }

        if (renderer is not null && ReferenceEquals(renderer.ActiveWorld, shadow))
            ApplyEnvironment(doc, renderer);

        shadow.RenderBuilder.RequestReBuild();
    }

    /// <summary>Applies <see cref="LevelDocument.Environment"/> live to the renderer's Sun, SkyLight, and Fog.</summary>
    public static void ApplyEnvironment(LevelDocument doc, Instanced3dDeferredRenderer renderer)
    {
        var env = doc.Environment;
        if (env is null) return;

        if (env["sun"] is JsonObject sunObj)
        {
            var tod = sunObj["timeOfDay"]?.GetValue<f32>() ?? renderer.Sun.TimeOfDay;
            var heading = sunObj["sunriseHeading"]?.GetValue<f32>() ?? renderer.Sun.SunriseHeading;
            renderer.Sun = renderer.Sun with { TimeOfDay = tod, SunriseHeading = heading };
        }

        if (env["sky"] is JsonObject skyObj)
        {
            var en = skyObj["enabled"]?.GetValue<bool>() ?? renderer.SkyLight.Enabled;
            var br = skyObj["brightness"]?.GetValue<f32>() ?? renderer.SkyLight.Brightness;
            renderer.SkyLight = renderer.SkyLight with { Enabled = en, Brightness = br };
        }

        if (env["fog"] is JsonObject fogObj)
        {
            var en = fogObj["enabled"]?.GetValue<bool>() ?? renderer.Fog.Enabled;
            var dens = fogObj["density"]?.GetValue<f32>() ?? renderer.Fog.Density;
            var col = PrefabDocument.ReadVec3(fogObj["color"], renderer.Fog.Color ?? new Vector3(0.7f, 0.8f, 0.9f));
            renderer.Fog = renderer.Fog with { Enabled = en, Density = dens, Color = col };
        }
    }

    private void SyncList(LevelDocument doc, List<LevelNode> nodes, Vector3 parentPos, Quaternion parentRot, Vector3 parentScale,
        NClientEcsWorld ecs, ref string? primaryModelPrefix, Func<AssetId, bool>? catalogContains)
    {
        var docPath = doc.FilePath ?? Path.Combine(Client.Editor.Workspace.EditorPaths.FindResourcesRoot(), "Levels", "unsaved.level.json");
        foreach (var node in nodes)
        {
            var worldPos = parentPos + Vector3.Transform(node.Position * parentScale, parentRot);
            var worldRot = Quaternion.Normalize(parentRot * node.Rotation);
            var worldScale = parentScale * node.Scale;

            var hasMesh = !string.IsNullOrEmpty(node.Mesh);
            var hasModel = !string.IsNullOrEmpty(node.Model);
            var hasPrefab = !string.IsNullOrEmpty(node.Prefab);
            var hasLight = node.Extras.TryGetValue("light", out var lightNode) && lightNode is JsonObject;

            if (hasModel)
            {
                var prefix = AssetPreviewResolver.ResolveModelKeyPrefix(node.Model, docPath, doc.Assets, catalogContains);
                if (prefix is not null && primaryModelPrefix is null)
                    primaryModelPrefix = prefix;
            }

            if (hasPrefab)
                ExpandPrefabNode(doc, docPath, node, worldPos, worldRot, worldScale, ecs, catalogContains);

            if (hasMesh || hasLight)
            {
                var entity = SpawnTracked(node.Id, ecs);
                ecs.Position.Set(entity, new Position(worldPos));
                ecs.Rotation.Set(entity, new Rotation(worldRot));
                ecs.Scale.Set(entity, new Scale { Value = worldScale });

                if (hasMesh)
                {
                    ecs.Renderable.Set(entity, new Renderable
                    {
                        Mesh = AssetPreviewResolver.Resolve(node.Mesh, docPath, doc.Assets, catalogContains),
                        Material = AssetPreviewResolver.Resolve(node.Material, docPath, doc.Assets, catalogContains),
                    });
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
                var size = PrefabDocument.ReadVec3(probeObj["size"] ?? probeObj["boxSize"], new Vector3(4)) * 0.5f;
                _overlays.Add((new RigidTransform(worldPos, worldRot), size, new Vector4(0.75f, 0.35f, 1f, 0.85f)));
            }

            SyncList(doc, node.Children, worldPos, worldRot, worldScale, ecs, ref primaryModelPrefix, catalogContains);
        }
    }

    private void ExpandPrefabNode(LevelDocument doc, string docPath, LevelNode node, Vector3 worldPos, Quaternion worldRot,
        Vector3 worldScale, NClientEcsWorld ecs, Func<AssetId, bool>? catalogContains)
    {
        var path = AssetPreviewResolver.ResolveFilePath(node.Prefab, docPath, doc.Assets);
        if (path is null || !File.Exists(path)) return;

        var writeUtc = File.GetLastWriteTimeUtc(path);
        if (!_prefabCache.TryGetValue(path, out var cached) || cached.WriteUtc != writeUtc)
        {
            try
            {
                var loaded = PrefabDocument.Load(path);
                _prefabCache[path] = cached = (writeUtc, loaded);
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidDataException)
            {
                _ = ex;
                return;
            }
        }

        var prefab = cached.Doc;
        for (var i = 0; i < prefab.Nodes.Count; i++)
        {
            var pNode = prefab.Nodes[i];
            var (lp, lr, ls) = prefab.ComputeWorldTransform(i);
            var ep = worldPos + Vector3.Transform(lp * worldScale, worldRot);
            var er = Quaternion.Normalize(worldRot * lr);
            var es = worldScale * ls;

            var entity = SpawnTracked(node.Id, ecs);
            ecs.Position.Set(entity, new Position(ep));
            ecs.Rotation.Set(entity, new Rotation(er));
            ecs.Scale.Set(entity, new Scale { Value = es });

            if (pNode.Components.TryGetValue("Renderable", out var rendObj))
            {
                ecs.Renderable.Set(entity, new Renderable
                {
                    Mesh = AssetPreviewResolver.Resolve(rendObj["Mesh"]?.GetValue<string>(), prefab.FilePath, catalogContains: catalogContains),
                    Material = AssetPreviewResolver.Resolve(rendObj["Material"]?.GetValue<string>(), prefab.FilePath, catalogContains: catalogContains),
                });
            }

            if (pNode.Components.TryGetValue("PointLight", out var lightObj))
            {
                ecs.PointLight.Set(entity, new PointLight
                {
                    Color = PrefabDocument.ReadVec3(lightObj["Color"], Vector3.One),
                    Intensity = lightObj["Intensity"]?.GetValue<f32>() ?? 10f,
                    Radius = lightObj["Radius"]?.GetValue<f32>() ?? 8f,
                });
            }
        }
    }

    private EntityId SpawnTracked(string nodeId, NClientEcsWorld ecs)
    {
        var entity = ecs.CreateEntity();
        if (!_nodeToEntities.TryGetValue(nodeId, out var list))
            _nodeToEntities[nodeId] = list = [];
        list.Add(entity);
        _entityToNode[entity] = nodeId;
        return entity;
    }

    public void AddLines(DebugLines lines, in CameraViews camera)
    {
        var around = camera.Shown.Position;
        foreach (var (xf, half, color) in _overlays)
            lines.AddVolume(xf, half, around, 200f, color);
    }
}
