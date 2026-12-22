using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Client.Editor.Assets;
using Client.Editor.Workspace;
using Client.Game;
using Client.Renderer;
using Client.Renderer.PbrRenderer;
using Common.Assets;
using Common.Ecs;
using Common.SpacialPartitioning;
using Server.Common.Assets.Cooking;

namespace Client.Editor.Documents;

/// <summary>
/// Projects a <see cref="LevelDocument"/> one-way into a shadow <see cref="RenderWorld"/>. Every mesh of a model, a
/// prefab or a node is an entity of its node, so nodes can be moved and picked; lights, probes, mood zones and the
/// environment go to the <see cref="Scene"/> as the cooker reads them, so the renderer treats them like a cooked level's.
/// </summary>
/// <param name="assets">Null without an asset source: models can't be shown then.</param>
/// <param name="materials">Shows the material files the level names; null to show only what the catalog has.</param>
[RequiresUnreferencedCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
[RequiresDynamicCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
public sealed class LevelShadowSync(RenderWorld shadow, PreviewAssets? assets, MaterialLibrary? materials = null) : IDebugLineSource, IDocumentPreview
{
    private static readonly StaticScene NoGeometry = new([], []);

    private const string PrefabSuffix = ".prefab.json";

    /// <summary>What <see cref="LevelCooker.ReadFeatures"/> looks at.</summary>
    private static readonly string[] FeatureKeys = ["light", "probe", "zone", "trigger"];

    private readonly PreviewEntities _entities = new(shadow.World);
    private readonly Dictionary<(AssetId Mesh, AssetId Material, ShadowCasting Shadows), PrefabComponent[]> _looks = [];
    private readonly Dictionary<string, PrefabSource> _prefabs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<AssetId, PrefabSource> _catalogPrefabs = [];
    private readonly Dictionary<string, string> _problems = [];
    private readonly List<PreviewShape> _shapes = [];
    private readonly List<LevelColliderInstance> _colliders = [];
    private readonly List<PhysicsMaterialData> _physicsMaterials = [];
    private readonly List<LevelTriggerVolume> _triggers = [];
    private readonly List<LevelLight> _lights = [];
    private readonly List<LevelProbe> _probes = [];
    private readonly List<LevelZone> _zones = [];

    /// <summary>Whether mood zones change the picture when the camera is in them.</summary>
    public bool ZonesApply
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (shadow.Scene.CurrentLevelData is { } shown) Publish(shown with { Zones = value ? [.. _zones] : [] });
        }
    } = true;

    public string? SelectedNode { get; set; }
    public IReadOnlyList<PreviewShape> Shapes => _shapes;

    /// <summary>The mood zones, also while they don't apply.</summary>
    public IReadOnlyList<LevelZone> Zones => _zones;

    /// <summary>The level's fixed geometry and its triggers, as a cook would make them collide, but without bounds.</summary>
    public LevelCollisionData Collision => new([.. _physicsMaterials], [.. _colliders], [.. _triggers]);

    /// <summary>The volumes around a point, such as the camera, and how far into a zone's blend it is.</summary>
    public string DescribeVolumesAt(Vector3 point)
    {
        List<string> inside = [];
        foreach (var zone in _zones)
            if (EnvironmentBlender.BoxWeight(point, zone.Position, zone.Rotation, zone.Size, zone.BlendDistance) is > 0 and var weight)
                inside.Add(string.Create(CultureInfo.InvariantCulture, $"{zone.Name} {weight:P0}"));
        foreach (var trigger in _triggers)
            if (EnvironmentBlender.BoxWeight(point, trigger.Position, trigger.Rotation, trigger.Size, 0) > 0)
                inside.Add(trigger.Name);
        return inside.Count == 0 ? "" : $"Inside {string.Join(", ", inside)}";
    }

    public string? NodeOf(EntityId entity) => _entities.NodeOf(entity);
    public IReadOnlyList<EntityId> EntitiesOf(string node) => _entities.Of(node);

    /// <summary>Why a node can't be shown or wouldn't cook, or null.</summary>
    public string? ProblemOf(string node) => _problems.GetValueOrDefault(node);

    /// <summary>Why the environment or the physics materials wouldn't cook, or null.</summary>
    public string? LevelProblem { get; private set; }

    /// <summary>Reads prefabs again on the next <see cref="Sync"/>, such as when the catalog has new parts for them.</summary>
    public void ForgetPrefabs() => _prefabs.Clear();

    /// <summary>Removes every entity, so that the next <see cref="Sync"/> puts all of them where the document says.</summary>
    public void Clear()
    {
        using var sync = shadow.World.Sync.EnterScope();
        _entities.Clear();
    }

    public void Sync(LevelDocument doc, Func<AssetId, bool>? catalogContains = null)
    {
        var context = new Context(doc,
            doc.FilePath ?? Path.Combine(EditorPaths.FindResourcesRoot(), "Levels", "unsaved.level.json"), materials, catalogContains);
        _problems.Clear();
        _shapes.Clear();
        _colliders.Clear();
        _physicsMaterials.Clear();
        _triggers.Clear();
        _lights.Clear();
        _probes.Clear();
        _zones.Clear();

        LevelProblem = null;
        ReadPhysicsMaterials(doc);

        var world = shadow.World;
        using (world.Sync.EnterScope())
        {
            if (world.Grid is null) world.InitGrid(new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1)));
            _entities.Begin();
            foreach (var node in doc.Nodes) Walk(node, Placement.Identity, context);
            _entities.End();
        }

        Publish(new LevelRenderData(NoGeometry, ReadEnvironment(doc, context), [.. _lights], [.. _probes],
            ZonesApply ? [.. _zones] : [], []));
    }

    /// <summary>Hands the scene new data only when something in it changed: the renderer captures all probes again then.</summary>
    private void Publish(LevelRenderData data)
    {
        if (shadow.Scene.CurrentLevelData is { } shown && shown.Environment == data.Environment &&
            shown.Lights.SequenceEqual(data.Lights) && shown.Probes.SequenceEqual(data.Probes) &&
            shown.Zones.SequenceEqual(data.Zones)) return;
        shadow.Scene.SetLevelData(data);
    }

    private void ReadPhysicsMaterials(LevelDocument doc)
    {
        if (doc.PhysicsMaterials is not { } materials) return;
        try
        {
            _physicsMaterials.AddRange(LevelCooker.ReadPhysicsMaterials(materials));
        }
        catch (InvalidDataException e)
        {
            LevelProblem = e.Message;
        }
    }

    private LevelEnvironment ReadEnvironment(LevelDocument doc, Context context)
    {
        try
        {
            return doc.Environment is { } environment
                ? LevelCooker.ReadEnvironment(environment, context.Resolve)
                : new LevelEnvironment();
        }
        catch (InvalidDataException e)
        {
            LevelProblem = e.Message;
            return shadow.Scene.CurrentLevelData?.Environment ?? new LevelEnvironment();
        }
    }

    private void Walk(LevelNode node, in Placement parent, Context context)
    {
        var at = parent.Child(node.Position, node.Rotation, node.Scale);
        var shapesBefore = _shapes.Count;
        try
        {
            Show(node, at, context);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or JsonException)
        {
            _problems[node.Id] = e.Message;
        }

        if (_shapes.Count == shapesBefore && _entities.Of(node.Id).Count == 0)
            _shapes.Add(PreviewShape.Place(node.Id, at.Position, at.Rotation));
        foreach (var child in node.Children) Walk(child, at, context);
    }

    private void Show(LevelNode node, in Placement at, Context context)
    {
        // First what can't fail, so a mistake in a node's features doesn't hide its mesh.
        var features = default(LevelNodeFeatures);
        var body = (PhysicsBodyKind.Static, -1);
        InvalidDataException? broken = null;
        try
        {
            body = BodyOf(node);
            features = LevelCooker.ReadFeatures(FeatureSource(node), at.Position, at.Rotation, at.Scale, context.Resolve);
        }
        catch (InvalidDataException e)
        {
            broken = e;
        }

        var solid = features.Channels ?? AssetChannels.Render | AssetChannels.Collision;
        if (!string.IsNullOrEmpty(node.Model)) ShowModel(node, at, solid, body, context);
        if (!string.IsNullOrEmpty(node.Mesh))
            ShowMesh(node, context.Resolve(node.Mesh), context.Resolve(node.Material ?? ""), at.Matrix, solid, body);

        if (!string.IsNullOrEmpty(node.Prefab)) ShowPrefab(node, at, features.Channels, body, context);
        else if (node.Extras.GetValueOrDefault("components") is JsonObject { Count: > 0 } components)
            Place(_entities.Take(node.Id, WithShadowsOf(node, context.Components.Read(components, node.Name))), at);

        ShowFeatures(node, features);
        if (broken is not null) throw broken;
        if (!string.IsNullOrEmpty(node.Mesh) && string.IsNullOrEmpty(node.Material) && (solid & AssetChannels.Render) != 0)
            throw new InvalidDataException("A mesh needs a material to be drawn.");
    }

    /// <summary>What a node's model is made of: its meshes and how often each is in it, once they are known.</summary>
    public IReadOnlyList<(string Mesh, i32 Count)> MeshesOf(LevelNode node, LevelDocument doc, Func<AssetId, bool>? catalogContains)
    {
        if (string.IsNullOrEmpty(node.Model) || assets is null ||
            AssetPreviewResolver.ResolveModelKeyPrefix(node.Model, doc.FilePath, doc.Assets, catalogContains) is not { } key ||
            assets.Model(AssetId.FromKey($"{key}/level"), out _) is not { } model) return [];
        return
        [
            .. model.Instances.CountBy(part => part.Mesh)
                .Select(mesh => (assets.Bounds(mesh.Key)?.Name ?? "", mesh.Value)).Where(mesh => mesh.Item1.Length > 0),
        ];
    }

    private void ShowModel(LevelNode node, in Placement at, AssetChannels channels, (PhysicsBodyKind Kind, i32 Material) body, Context context)
    {
        var key = AssetPreviewResolver.ResolveModelKeyPrefix(node.Model, context.Path, context.Doc.Assets, context.CatalogContains)
                  ?? throw new InvalidDataException($"There is no model {node.Model}.");
        string? problem = null;
        var model = assets?.Model(AssetId.FromKey($"{key}/level"), out problem);
        if (model is not null)
        {
            var materials = ReplacedMaterials(node, context);
            var dynamic = DynamicMeshes(node);
            foreach (var part in model.Instances)
            {
                var material = materials.GetValueOrDefault(part.Material, part.Material);
                var transform = part.Transform * at.Matrix;
                if (dynamic is not null && assets!.Bounds(part.Mesh)?.Name is { } name && dynamic[name] is { } surface)
                    ShowBody(node, part.Mesh, material, transform, surface.ToString());
                else ShowMesh(node, part.Mesh, material, transform, channels, body);
            }
        }

        if (problem is not null) throw new InvalidDataException($"{node.Model} can't be shown until it is cooked: {problem}");
    }

    /// <summary>The node's <c>materials</c>: which of the model's are drawn as another.</summary>
    private static Dictionary<AssetId, AssetId> ReplacedMaterials(LevelNode node, Context context)
    {
        Dictionary<AssetId, AssetId> replaced = [];
        if (node.Extras.GetValueOrDefault("materials") is not JsonObject materials) return replaced;
        foreach (var (name, reference) in materials)
            if (reference is JsonValue value && value.TryGetValue<string>(out var material))
                replaced[context.Resolve($"{node.Model}#material/{name}")] = context.Resolve(material);
        return replaced;
    }

    private void ShowMesh(LevelNode node, AssetId mesh, AssetId material, in Matrix4x4 transform, AssetChannels channels,
        (PhysicsBodyKind Kind, i32 Material) body, ShadowCasting shadows = ShadowCasting.On)
    {
        if (body.Kind == PhysicsBodyKind.Dynamic)
        {
            ShowBody(node, mesh, material, transform, body.Material < 0 ? null : _physicsMaterials[body.Material].Name);
            return;
        }

        if ((channels & AssetChannels.Collision) != 0)
            _colliders.Add(new LevelColliderInstance(mesh, transform, default, default, body.Kind, body.Material));
        if ((channels & AssetChannels.Render) == 0) return;
        if (!node.CastShadows) shadows = ShadowCasting.Off;
        if (!_looks.TryGetValue((mesh, material, shadows), out var look))
            _looks[(mesh, material, shadows)] = look =
                [PrefabComponent.Of(new Renderable { Mesh = mesh, Material = material, Shadows = shadows })];
        // Entities can't be sheared, so a turned part of an unevenly scaled node only comes close.
        if (!Matrix4x4.Decompose(transform, out var scale, out var rotation, out var position))
            (scale, rotation, position) = (Vector3.One, Quaternion.Identity, transform.Translation);
        Place(_entities.Take(node.Id, look), new Placement(transform, position, rotation, scale));
    }

    /// <summary>A part that the servers make a dynamic body of; it needs its size, so it comes once that is known.</summary>
    private void ShowBody(LevelNode node, AssetId mesh, AssetId material, in Matrix4x4 transform, string? surface)
    {
        if (assets?.Bounds(mesh) is not { } bounds) return;
        var (components, position, rotation, scale) = LevelCooker.DynamicPart(mesh, material, bounds.Min, bounds.Max, transform,
            LevelCooker.SurfaceOf(surface, node.Name), node.Name);
        Place(_entities.Take(node.Id, WithShadowsOf(node, components)), new Placement(transform, position, rotation, scale));
    }

    private static IReadOnlyList<PrefabComponent> WithShadowsOf(LevelNode node, IReadOnlyList<PrefabComponent> components) =>
        node.CastShadows ? components : PrefabComponent.WithoutShadows(components);

    /// <summary>The names of the model's meshes that are bodies, with their surfaces.</summary>
    private static JsonObject? DynamicMeshes(LevelNode node) =>
        (node.Extras.GetValueOrDefault("physics") as JsonObject)?["dynamicMeshes"] as JsonObject;

    private void ShowPrefab(LevelNode node, in Placement at, AssetChannels? channels, (PhysicsBodyKind Kind, i32 Material) body, Context context)
    {
        if (PrefabOf(node, context) is not { } prefab) return; // it is on its way

        // The server makes entities of it, unless its channels bake it into the level.
        var spawned = channels is not { } set || (set & AssetChannels.Logic) != 0;
        if (!spawned)
        {
            foreach (var (look, local) in prefab.Baked)
                ShowMesh(node, look.Mesh, look.Material, local * at.Matrix, channels!.Value, body, look.Shadows);
            return;
        }

        var overrides = (node.Extras.GetValueOrDefault("overrides") ?? node.Extras.GetValueOrDefault("components")) as JsonObject;
        var entities = new EntityId[prefab.Data.Entities.Count];
        for (var i = 0; i < entities.Length; i++)
        {
            var components = prefab.Data.Entities[i].Components;
            if (i == 0 && overrides is { Count: > 0 })
            {
                var replaced = context.Components.Read(overrides, node.Name);
                components = [.. components.Where(old => replaced.All(component => component.Type != old.Type)), .. replaced];
            }

            entities[i] = _entities.Take(node.Id, WithShadowsOf(node, components));
        }

        PrefabSpawner.Place(shadow.World, prefab.Data, entities, at.Position, at.Rotation, at.Scale);
    }

    /// <summary>What a cook bakes of a prefab into the level: its meshes, relative to the node.</summary>
    private static List<(Renderable Look, Matrix4x4 Transform)> Bake(PrefabData prefab)
    {
        List<(Renderable, Matrix4x4)> baked = [];
        var scratch = new EcsWorld(EcsSide.Client);
        var entities = PrefabSpawner.Spawn(scratch, prefab, Vector3.Zero, Quaternion.Identity);
        for (var i = 0; i < entities.Length; i++)
        {
            if (!scratch.Store<Renderable>().TryGet(entities[i], out var look) || look.Mesh.IsEmpty) continue;
            baked.Add((look, Matrix4x4.CreateScale(scratch.Store<Scale>().Get(entities[i]).Value) *
                             Matrix4x4.CreateFromQuaternion(scratch.Store<Rotation>().Get(entities[i]).Value) *
                             Matrix4x4.CreateTranslation(scratch.Store<Position>().Get(entities[i]).Value)));
        }

        return baked;
    }

    /// <summary>The prefab a node names, by its file or as the catalog has it, or null while that loads.</summary>
    /// <exception cref="InvalidDataException">There is no such prefab.</exception>
    private PrefabSource? PrefabOf(LevelNode node, Context context)
    {
        var name = AssetPreviewResolver.ExpandAlias(node.Prefab!.Trim(), context.Doc.Assets);
        if (name.EndsWith(PrefabSuffix, StringComparison.OrdinalIgnoreCase))
        {
            var path = AssetPreviewResolver.ResolveFilePath(name, context.Path)!;
            return File.Exists(path) ? Prefab(path, context) : throw new InvalidDataException($"There is no prefab file {path}.");
        }

        var id = context.Resolve(name);
        string? problem = null;
        if (assets?.Prefab(id, out problem) is not { } data)
            return problem is null ? null : throw new InvalidDataException($"The prefab {name} can't be shown: {problem}");
        if (_catalogPrefabs.TryGetValue(id, out var known) && ReferenceEquals(known.Data, data)) return known;
        return _catalogPrefabs[id] = new PrefabSource(default, data, Bake(data), null);
    }

    private PrefabSource Prefab(string path, Context context)
    {
        var written = File.GetLastWriteTimeUtc(path);
        if (_prefabs.TryGetValue(path, out var known) && known.Written == written) return known;
        var components = known?.Components ??
                         new ComponentReader(context.ResolverFor(path));
        var data = PrefabDocument.Load(path).ToData(components);
        return _prefabs[path] = new PrefabSource(written, data, Bake(data), components);
    }

    private void ShowFeatures(LevelNode node, in LevelNodeFeatures features)
    {
        if (features.Light is { } light)
        {
            _lights.Add(light);
            _shapes.Add(PreviewShape.Light(node.Id, light.Position, light.Color, light.Intensity, light.Radius));
        }

        if (features.Probe is { } probe)
        {
            _probes.Add(probe);
            _shapes.Add(PreviewShape.Box(node.Id, PreviewShapeKind.Probe, probe.Position, probe.Rotation, probe.Size,
                new Vector4(0.35f, 0.6f, 1, 1)));
        }

        if (features.Zone is { } zone)
        {
            _zones.Add(zone);
            _shapes.Add(PreviewShape.Box(node.Id, PreviewShapeKind.Zone, zone.Position, zone.Rotation, zone.Size, PhysicsDebugView.Mood));
        }

        if (features.Trigger is { } trigger)
        {
            _triggers.Add(trigger);
            _shapes.Add(PreviewShape.Box(node.Id, PreviewShapeKind.Trigger, trigger.Position, trigger.Rotation, trigger.Size,
                PhysicsDebugView.ColorOf(trigger)));
        }
    }

    private void Place(EntityId entity, in Placement at)
    {
        var world = shadow.World;
        world.Position.Set(entity, new Position(at.Position));
        world.Rotation.Set(entity, new Rotation(at.Rotation));
        world.Scale.Set(entity, new Scale { Value = at.Scale });
    }

    /// <summary>Tags are left out: they don't show, and a fresh list of them would make every light look changed.</summary>
    private static JsonObject FeatureSource(LevelNode node)
    {
        var source = new JsonObject { ["name"] = node.Name };
        if (node.Extras.GetValueOrDefault("channels") is { } channels) source["channels"] = channels.DeepClone();
        else if (!string.IsNullOrEmpty(node.Channels)) source["channels"] = node.Channels;
        foreach (var key in FeatureKeys)
            if (node.Extras.GetValueOrDefault(key) is { } feature) source[key] = feature.DeepClone();
        return source;
    }

    /// <exception cref="InvalidDataException">The level doesn't declare the physics material.</exception>
    private (PhysicsBodyKind Kind, i32 Material) BodyOf(LevelNode node)
    {
        if (node.Extras.GetValueOrDefault("physics") is not JsonObject physics) return (PhysicsBodyKind.Static, -1);
        var kind = Enum.TryParse<PhysicsBodyKind>(Text("body"), ignoreCase: true, out var read) ? read : PhysicsBodyKind.Static;
        if (Text("material") is not { Length: > 0 } name) return (kind, -1);
        var material = _physicsMaterials.FindIndex(known => known.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return material >= 0
            ? (kind, material)
            : throw new InvalidDataException($"Unknown physics material '{name}'; the level has to declare it.");

        string? Text(string key) => physics[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    public void AddLines(DebugLines lines, in CameraViews camera)
    {
        var around = camera.Shown.Position;
        foreach (var shape in _shapes) shape.AddLines(lines, around, shape.Node == SelectedNode);
    }

    private sealed record PrefabSource(DateTime Written, PrefabData Data,
        List<(Renderable Look, Matrix4x4 Transform)> Baked, ComponentReader? Components);

    /// <summary>A sync's document and what its references mean.</summary>
    private sealed class Context(LevelDocument doc, string path, MaterialLibrary? materials, Func<AssetId, bool>? catalogContains)
    {
        private ComponentReader? _components;

        public LevelDocument Doc => doc;
        public string Path => path;
        public Func<AssetId, bool>? CatalogContains => catalogContains;
        public ComponentReader Components => _components ??= new ComponentReader(Resolve);

        public AssetId Resolve(string reference) => Resolve(reference, path, doc.Assets);

        /// <summary>For the references of a file the level uses.</summary>
        public Func<string, AssetId> ResolverFor(string file) => reference => Resolve(reference, file, null);

        private AssetId Resolve(string reference, string file, Dictionary<string, string>? aliases) => materials is null
            ? AssetPreviewResolver.Resolve(reference, file, aliases, catalogContains)
            : materials.Resolve(reference, file, aliases);
    }

    /// <summary>Where a node is, the way <see cref="LevelCooker"/> works it out.</summary>
    private readonly record struct Placement(Matrix4x4 Matrix, Vector3 Position, Quaternion Rotation, Vector3 Scale)
    {
        public static readonly Placement Identity = new(Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One);

        public Placement Child(Vector3 position, Quaternion rotation, Vector3 scale) => new(
            Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position) * Matrix,
            Vector3.Transform(position, Matrix), Quaternion.Normalize(Rotation * rotation), Scale * scale);
    }
}
