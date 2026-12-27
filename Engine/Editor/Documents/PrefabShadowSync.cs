using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Engine.Editor.Assets;
using Engine.Editor.Workspace;
using Engine.Client.Core.Game;
using Engine.Client.Renderer;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.Core.Assets.Cooking;

namespace Engine.Editor.Documents;

/// <summary>
/// Projects a <see cref="PrefabDocument"/> one-way into an isolated shadow <see cref="RenderWorld"/>, one entity per
/// node with the components a cook would give it, or all those of a prefab it stands for, and shows its colliders and lights as lines.
/// </summary>
/// <param name="assets">Null without an asset source: prefabs of the catalog can't be shown in this one then.</param>
/// <param name="materials">Shows the material files the prefab names; null to show only what the catalog has.</param>
[RequiresUnreferencedCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
[RequiresDynamicCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
public sealed class PrefabShadowSync(RenderWorld shadow, PreviewAssets? assets, MaterialLibrary? materials = null) : IDebugLineSource, IDocumentPreview
{
    private readonly PreviewEntities _entities = new(shadow.World);
    private readonly PreviewPrefabs _prefabs = new(assets);
    private readonly List<(Shape Shape, RigidTransform Transform, Vector4 Color)> _colliders = [];
    private readonly List<PreviewShape> _shapes = [];
    private readonly Dictionary<string, string> _problems = [];

    /// <summary>What each node showed last, for while its components can't be read.</summary>
    private readonly Dictionary<string, List<PrefabComponent>> _components = [];

    private string? _path;
    private Func<AssetId, bool>? _catalogContains;
    private ComponentReader? _reader;

    public string? SelectedNode { get; set; }
    public IReadOnlyList<PreviewShape> Shapes => _shapes;
    public string? NodeOf(EntityId entity) => _entities.NodeOf(entity);
    public IReadOnlyList<EntityId> EntitiesOf(string node) => _entities.Of(node);
    public string? ProblemOf(string node) => _problems.GetValueOrDefault(node);

    /// <summary>Reads contained prefabs again on the next <see cref="Sync"/>, such as when the catalog has new parts for them.</summary>
    public void ForgetPrefabs() => _prefabs.Forget();

    /// <summary>Removes every entity, so that the next <see cref="Sync"/> puts all of them where the document says.</summary>
    public void Clear()
    {
        using var sync = shadow.World.Sync.EnterScope();
        _entities.Clear();
    }

    public void Sync(PrefabDocument doc, Func<AssetId, bool>? catalogContains = null)
    {
        _path = doc.FilePath ?? Path.Combine(EditorPaths.FindContentRoot(), "Props", "unsaved.prefab.json");
        _catalogContains = catalogContains;
        _reader ??= new ComponentReader(reference => Resolve(reference, _path));

        var world = shadow.World;
        using var sync = world.Sync.EnterScope();
        if (world.Grid is null) world.InitGrid(new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1)));

        _colliders.Clear();
        _shapes.Clear();
        _problems.Clear();
        _entities.Begin();
        for (var i = 0; i < doc.Nodes.Count; i++)
        {
            var node = doc.Nodes[i];
            var (position, rotation, scale) = doc.ComputeWorldTransform(i);
            var components = Read(node, _reader);
            if (string.IsNullOrEmpty(node.Prefab))
            {
                var entity = _entities.Take(node.Id, components);
                world.Position.Set(entity, new Position(position));
                world.Rotation.Set(entity, new Rotation(rotation));
                world.Scale.Set(entity, new Scale { Value = scale });
                if (!AddShapes(node.Id, entity)) _shapes.Add(PreviewShape.Place(node.Id, position, rotation));
                continue;
            }

            var visible = false;
            if (Contained(node, _path) is { } prefab)
                foreach (var entity in _entities.Take(node.Id, prefab.Data, components, position, rotation, scale))
                    visible |= AddShapes(node.Id, entity);
            if (!visible) _shapes.Add(PreviewShape.Place(node.Id, position, rotation));
        }

        _entities.End();
    }

    private AssetId Resolve(string reference, string file) => materials is null
        ? AssetPreviewResolver.Resolve(reference, file, catalogContains: _catalogContains)
        : materials.Resolve(reference, file, null);

    /// <summary>The prefab a node stands for, or null while it loads or if it can't be shown.</summary>
    private PreviewPrefab? Contained(PrefabNode node, string path)
    {
        try
        {
            return _prefabs.Find(node.Prefab!.Trim(), path, Resolve);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or JsonException)
        {
            _problems[node.Id] = e.Message;
            return null;
        }
    }

    /// <summary>Adds what an entity has that isn't drawn. Returns false if there is nothing to see of it.</summary>
    private bool AddShapes(string node, EntityId entity)
    {
        var world = shadow.World;
        var position = world.Position.Get(entity).Value;
        var rotation = world.Rotation.Get(entity).Value;
        if (world.Store<RigidBody>().TryGet(entity, out var body)) AddCollider(body, position, rotation, world.Scale.Get(entity).Value);
        if (world.PointLight.TryGet(entity, out var light))
        {
            _shapes.Add(PreviewShape.Light(node, position + Vector3.Transform(light.Offset, rotation), light.Color,
                light.Intensity, light.Radius));
            return true;
        }

        return world.Renderable.TryGet(entity, out var look) && !look.Mesh.IsEmpty;
    }

    private List<PrefabComponent> Read(PrefabNode node, ComponentReader reader)
    {
        try
        {
            return _components[node.Id] = reader.Read(
                node.Components.Select(component => KeyValuePair.Create(component.Key, (JsonNode?)component.Value)), node.Name);
        }
        catch (InvalidDataException e)
        {
            _problems[node.Id] = e.Message;
            return _components.GetValueOrDefault(node.Id) ?? [];
        }
    }

    private void AddCollider(in RigidBody body, Vector3 position, Quaternion rotation, Vector3 scale)
    {
        var size = body.Size * scale;
        Shape? shape = body.Shape switch
        {
            ColliderShape.Box when size is { X: > 0, Y: > 0, Z: > 0 } => ConvexHull.Box(size),
            ColliderShape.Sphere when size.X > 0 => new SphereShape(size.X),
            ColliderShape.Capsule when size is { X: > 0, Y: >= 0 } => new CapsuleShape(size.Y, size.X),
            _ => null,
        };
        if (shape is null) return;
        _colliders.Add((shape, new RigidTransform(position, rotation), body.Type switch
        {
            BodyType.Static => PhysicsDebugView.Resting,
            BodyType.Kinematic => PhysicsDebugView.Kinematic,
            _ => PhysicsDebugView.Moving,
        }));
    }

    public void AddLines(DebugLines lines, in CameraViews camera)
    {
        var around = camera.Shown.Position;
        var near = Aabb.Around(around, new Vector3(200));
        foreach (var (shape, transform, color) in _colliders) lines.Add(shape, transform, near, color);
        foreach (var shape in _shapes) shape.AddLines(lines, around, shape.Node == SelectedNode);
    }
}
