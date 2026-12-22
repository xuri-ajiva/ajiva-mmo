using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Common.Assets;
using Common.Ecs;
using Common.Physics;
using MemoryPack;

namespace Server.Common.Assets.Cooking;

/// <summary>
/// Cooks a <c>*.level.json</c> source into an <see cref="AssetType.Level"/> asset with channel-separated binary blobs:
/// <see cref="LevelRenderData"/> (<see cref="AssetChannels.Render"/>),
/// <see cref="LevelCollisionData"/> (<see cref="AssetChannels.Collision"/>), and
/// <see cref="LevelLogicData"/> (<see cref="AssetChannels.Logic"/>).
/// </summary>
[RequiresUnreferencedCode("Reads ECS components through reflection-based System.Text.Json; editor tooling only.")]
[RequiresDynamicCode("Reads ECS components through reflection-based System.Text.Json; editor tooling only.")]
public sealed class LevelCooker(
    CookSession session,
    IReadOnlyDictionary<AssetId, AssetType> known,
    ModelSources? models = null,
    TagRegistry? tags = null,
    bool allowNewTags = false,
    ILogger? logger = null)
{
    public const string LevelSuffix = ".level.json";
    private const string PrefabSuffix = ".prefab.json";

    private static readonly JsonSerializerOptions SourceOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters =
        {
            new JsonStringEnumConverter<LevelToneMapper>(),
            new JsonStringEnumConverter<LevelLightKind>(),
            new JsonStringEnumConverter<LevelLightMotionKind>(),
            new JsonStringEnumConverter<PhysicsBodyKind>(),
            new JsonStringEnumConverter<SurfaceMaterial>(),
        },
    };

    private readonly Dictionary<string, (AssetId Id, PrefabData Data)> _cookedPrefabs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CookedLevel> _cookedSubLevels = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _activeLevels = new(StringComparer.OrdinalIgnoreCase);
    private readonly PrefabCooker _prefabCooker = new(session, known, models);
    private readonly TagRegistry _tags = tags ?? TagRegistry.Empty;

    private sealed record CookedLevel(AssetId Id, LevelRenderData Render, LevelCollisionData Collision, LevelLogicData Logic);

    /// <param name="key">The level's key; its id is <c>AssetId.FromKey($"{key}/level")</c>.</param>
    public AssetId Cook(string path, string key)
    {
        var fullPath = Path.GetFullPath(path);
        if (!_activeLevels.Add(fullPath))
            throw new InvalidDataException($"Level {key}: cyclic sub-level reference through {fullPath}.");
        try
        {
            using var stream = File.OpenRead(fullPath);
            return CookCore(stream, key, Path.GetDirectoryName(fullPath)).Id;
        }
        finally
        {
            _activeLevels.Remove(fullPath);
        }
    }

    public AssetId Cook(Stream json, string key, string? directory = null) =>
        CookCore(json, key, directory).Id;

    private CookedLevel CookCore(Stream json, string key, string? directory)
    {
        LevelSource source;
        try
        {
            source = JsonSerializer.Deserialize<LevelSource>(json, SourceOptions)
                     ?? throw new InvalidDataException($"Level {key} is empty.");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"Level {key}: {e.Message}", e);
        }

        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, target) in source.Assets ?? [])
        {
            ValidateAlias(alias, target, $"Level {key}, assets");
            aliases[alias] = target;
        }

        var preloadTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, target) in source.Preload ?? [])
        {
            ValidateAlias(alias, target, $"Level {key}, preload");
            preloadTargets[alias] = target;
            aliases.TryAdd(alias, target);
        }

        var dependencies = new Dictionary<AssetId, AssetChannels>();
        var componentReferences = new Dictionary<AssetId, string>();
        var componentOptions = PrefabCooker.CreateComponentOptions(componentReferences,
            reference => ResolveAsset(reference, key, directory, aliases, out _));

        // Cook preload assets and add them to the level closure so clients and workers preload them.
        var preloadMap = new Dictionary<string, AssetId>(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, target) in preloadTargets)
        {
            var preloadId = ResolveAsset(target, key, directory, aliases, out var type);
            preloadMap[alias] = preloadId;
            AddDependency(dependencies, preloadId, DefaultChannelsForType(type));
        }

        // Build physics material table.
        var physicsMaterials = ConvertPhysicsMaterials(source.PhysicsMaterials, $"Level {key}");
        var physicsMaterialIndices = new Dictionary<string, i32>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < physicsMaterials.Count; i++) physicsMaterialIndices[physicsMaterials[i].Name] = i;

        var environment = ConvertEnvironment(source.Environment, $"Level {key}", reference =>
        {
            var texture = ResolveAsset(reference, key, directory, aliases, out _);
            AddDependency(dependencies, texture, AssetChannels.Render);
            return texture;
        });

        var staticInstances = new List<StaticMeshInstance>();
        var meshBounds = new Dictionary<AssetId, (Vector3 Min, Vector3 Max)>();
        var lights = new List<LevelLight>();
        var probes = new List<LevelProbe>();
        var zones = new List<LevelZone>();
        var subLevels = new List<LevelSubLevel>();
        var colliders = new List<LevelColliderInstance>();
        var triggers = new List<LevelTriggerVolume>();
        var spawns = new List<LevelSpawn>();
        var markers = new List<LevelMarker>();
        var scripts = new List<LevelScriptBinding>();

        var context = new WalkContext(
            key, directory, aliases, dependencies, componentReferences, componentOptions,
            physicsMaterialIndices, staticInstances, meshBounds, lights, probes, zones, subLevels,
            colliders, triggers, spawns, markers, scripts);

        var rootNodes = source.Nodes ?? [];
        for (var i = 0; i < rootNodes.Length; i++)
        {
            WalkNode(rootNodes[i], $"node[{i}]", Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One, context);
        }

        // Add any asset references discovered inside inline/override components.
        foreach (var (refId, refText) in componentReferences)
        {
            var refType = FindAssetType(refId)
                          ?? throw new InvalidDataException(
                              $"Level {key} refers to {refText} ({refId}), which is not in the catalog.");
            AddDependency(dependencies, refId, DefaultChannelsForType(refType));
        }

        var staticScene = new StaticScene(staticInstances,
            [.. meshBounds.Select(pair => new StaticMeshBounds(pair.Key, pair.Value.Min, pair.Value.Max))]);
        var renderData = new LevelRenderData(staticScene, environment, lights, probes, zones, subLevels);
        var collisionData = new LevelCollisionData(physicsMaterials, colliders, triggers);
        var logicData = new LevelLogicData(spawns, markers, scripts, preloadMap, subLevels);

        var id = AssetId.FromKey($"{key}/level");
        session.Add(new AssetEntry(id, AssetType.Level, key,
            [
                session.WriteBlob(AssetChannels.Render, 0, MemoryPackSerializer.Serialize(renderData)),
                session.WriteBlob(AssetChannels.Collision, 0, MemoryPackSerializer.Serialize(collisionData)),
                session.WriteBlob(AssetChannels.Logic, 0, MemoryPackSerializer.Serialize(logicData)),
            ],
            [.. dependencies.Select(pair => new AssetDependency(pair.Key, pair.Value))]));

        return new CookedLevel(id, renderData, collisionData, logicData);
    }

    private sealed record WalkContext(
        string LevelKey,
        string? Directory,
        Dictionary<string, string> Aliases,
        Dictionary<AssetId, AssetChannels> Dependencies,
        Dictionary<AssetId, string> ComponentReferences,
        JsonSerializerOptions ComponentOptions,
        Dictionary<string, i32> PhysicsMaterialIndices,
        List<StaticMeshInstance> StaticInstances,
        Dictionary<AssetId, (Vector3 Min, Vector3 Max)> MeshBounds,
        List<LevelLight> Lights,
        List<LevelProbe> Probes,
        List<LevelZone> Zones,
        List<LevelSubLevel> SubLevels,
        List<LevelColliderInstance> Colliders,
        List<LevelTriggerVolume> Triggers,
        List<LevelSpawn> Spawns,
        List<LevelMarker> Markers,
        List<LevelScriptBinding> Scripts);

    private void WalkNode(
        LevelNodeSource node,
        string fallbackName,
        Matrix4x4 parentMatrix,
        Vector3 parentPosition,
        Quaternion parentRotation,
        Vector3 parentScale,
        WalkContext ctx)
    {
        var name = string.IsNullOrWhiteSpace(node.Name) ? fallbackName : node.Name;
        var nodeContext = $"Level {ctx.LevelKey}, node '{name}'";

        var localPos = ToVector3(node.Position, Vector3.Zero, $"{nodeContext}.position");
        var localRot = ToRotation(node.Rotation, $"{nodeContext}.rotation");
        var localScale = ToVector3(node.Scale, Vector3.One, $"{nodeContext}.scale");

        var localMatrix = Matrix4x4.CreateScale(localScale) *
                          Matrix4x4.CreateFromQuaternion(localRot) *
                          Matrix4x4.CreateTranslation(localPos);
        var worldMatrix = localMatrix * parentMatrix;
        var worldPos = Vector3.Transform(localPos, parentMatrix);
        var worldRot = Quaternion.Normalize(parentRotation * localRot);
        var worldScale = parentScale * localScale;

        var validatedTags = _tags.Validate(node.Tags, nodeContext, allowNewTags, logger);
        var explicitChannels = ParseChannels(node.Channels, nodeContext);

        var bodyKind = node.Physics?.Body ?? PhysicsBodyKind.Static;
        var anchor = node.Physics?.Anchor ?? false;
        var materialIndex = ResolvePhysicsMaterial(node.Physics?.Material, ctx.PhysicsMaterialIndices, nodeContext);
        var castShadows = node.CastShadows ?? true;
        var shadows = castShadows ? ShadowCasting.On : ShadowCasting.Off;

        // 1. Model placement
        if (node.Model is { Length: > 0 } modelRef)
        {
            var channels = explicitChannels ?? LevelChannelPreset.Solid.ToChannels();
            var model = ResolveModel(modelRef, ctx.LevelKey, ctx.Directory, ctx.Aliases, nodeContext);
            var modelBounds = model.Scene.Meshes.ToDictionary(b => b.Mesh, b => (b.Min, b.Max));

            var replacements = (node.Materials ?? []).ToDictionary(
                pair => ResolveMaterial($"{modelRef}#material/{pair.Key}", ctx, nodeContext),
                pair => ResolveMaterial(pair.Value, ctx, nodeContext));

            var dynamic = DynamicMeshes(node.Physics, model, nodeContext);
            foreach (var inst in model.Scene.Instances)
            {
                var material = replacements.GetValueOrDefault(inst.Material, inst.Material);
                var instTransform = inst.Transform * worldMatrix;
                var localBounds = modelBounds[inst.Mesh];
                if (dynamic.TryGetValue(inst.Mesh, out var surface))
                {
                    SpawnBody(inst.Mesh, material, localBounds, instTransform, surface);
                    continue;
                }

                if ((channels & AssetChannels.Render) != 0)
                {
                    ctx.StaticInstances.Add(new StaticMeshInstance(inst.Mesh, material, instTransform, shadows));
                    ctx.MeshBounds[inst.Mesh] = localBounds;
                    AddDependency(ctx.Dependencies, inst.Mesh, AssetChannels.Render);
                    AddDependency(ctx.Dependencies, material, AssetChannels.Render);
                }

                if ((channels & AssetChannels.Collision) != 0)
                {
                    var (worldMin, worldMax) = ModelCooker.TransformBounds(localBounds, instTransform);
                    ctx.Colliders.Add(new LevelColliderInstance(
                        inst.Mesh, instTransform, worldMin, worldMax, bodyKind, materialIndex, anchor, validatedTags));
                    AddDependency(ctx.Dependencies, inst.Mesh, AssetChannels.Collision);
                }
            }
        }

        // 2. Single mesh + material placement
        if (node.Mesh is { Length: > 0 } meshRef)
        {
            var channels = explicitChannels ?? LevelChannelPreset.Solid.ToChannels();
            var meshId = ResolveAsset(meshRef, ctx.LevelKey, ctx.Directory, ctx.Aliases, out var meshType);
            if (meshType != AssetType.Mesh)
                throw new InvalidDataException($"{nodeContext}: mesh '{meshRef}' resolved to {meshType}, expected Mesh.");

            var localBounds = GetMeshBounds(meshId);
            if (bodyKind == PhysicsBodyKind.Dynamic)
            {
                var material = node.Material is { Length: > 0 } reference
                    ? ResolveMaterial(reference, ctx, nodeContext)
                    : throw new InvalidDataException($"{nodeContext}: dynamic mesh '{meshRef}' needs a material.");
                SpawnBody(meshId, material, localBounds, worldMatrix, SurfaceOf(node.Physics?.Material, nodeContext));
                channels = AssetChannels.None;
            }

            if ((channels & AssetChannels.Render) != 0)
            {
                if (node.Material is not { Length: > 0 } matRef)
                    throw new InvalidDataException($"{nodeContext}: mesh '{meshRef}' needs a material when rendered.");
                var matId = ResolveMaterial(matRef, ctx, nodeContext);
                ctx.StaticInstances.Add(new StaticMeshInstance(meshId, matId, worldMatrix, shadows));
                ctx.MeshBounds[meshId] = localBounds;
                AddDependency(ctx.Dependencies, meshId, AssetChannels.Render);
                AddDependency(ctx.Dependencies, matId, AssetChannels.Render);
            }

            if ((channels & AssetChannels.Collision) != 0)
            {
                var colliderMeshId = node.Physics?.Collider is { Length: > 0 } colRef
                    ? ResolveAsset(colRef, ctx.LevelKey, ctx.Directory, ctx.Aliases, out _)
                    : meshId;
                var colBounds = GetMeshBounds(colliderMeshId);
                var (worldMin, worldMax) = ModelCooker.TransformBounds(colBounds, worldMatrix);
                ctx.Colliders.Add(new LevelColliderInstance(
                    colliderMeshId, worldMatrix, worldMin, worldMax, bodyKind, materialIndex, anchor, validatedTags));
                AddDependency(ctx.Dependencies, colliderMeshId, AssetChannels.Collision);
            }
        }

        // 3. Prefab placement (baked into StaticScene when Logic is absent, spawned on server when Logic is present)
        if (node.Prefab is { Length: > 0 } prefabRef)
        {
            var channels = explicitChannels ?? LevelChannelPreset.Actor.ToChannels();
            var (prefabId, prefabData) = ResolvePrefab(prefabRef, ctx.LevelKey, ctx.Directory, ctx.Aliases, nodeContext);
            var overrides = PrefabCooker.ReadComponents(node.Overrides ?? node.Components, nodeContext, ctx.ComponentOptions);

            if ((channels & AssetChannels.Logic) != 0)
            {
                var spawnBody = node.Physics?.Body ?? PhysicsBodyKind.Dynamic;
                ctx.Spawns.Add(new LevelSpawn(
                    name, prefabId, worldPos, worldRot, worldScale, overrides,
                    spawnBody, node.Physics?.Material, anchor, validatedTags, castShadows));
                AddDependency(ctx.Dependencies, prefabId, channels);
            }
            else
            {
                if (prefabData is null)
                    throw new InvalidDataException(
                        $"{nodeContext}: prefab '{prefabRef}' cannot be baked statically because its PrefabData is not in this cook session.");
                BakePrefabStatic(prefabData, worldMatrix, channels, bodyKind, materialIndex, anchor, castShadows, validatedTags, ctx);
            }
        }
        else if (node.Components is { Count: > 0 })
        {
            // 4. Inline ECS entity (no prefab)
            var channels = explicitChannels ?? LevelChannelPreset.Actor.ToChannels();
            var components = PrefabCooker.ReadComponents(node.Components, nodeContext, ctx.ComponentOptions);
            var spawnBody = node.Physics?.Body ?? PhysicsBodyKind.Dynamic;
            ctx.Spawns.Add(new LevelSpawn(
                name, default, worldPos, worldRot, worldScale, components,
                spawnBody, node.Physics?.Material, anchor, validatedTags, castShadows));
        }

        // 5. to 8. Light, reflection probe, mood zone, trigger / physics volume
        var features = FeaturesOf(node, name, nodeContext, worldPos, worldRot, worldScale, explicitChannels, validatedTags,
            reference =>
            {
                var texture = ResolveAsset(reference, ctx.LevelKey, ctx.Directory, ctx.Aliases, out _);
                AddDependency(ctx.Dependencies, texture, AssetChannels.Render);
                return texture;
            });
        if (features.Light is { } light) ctx.Lights.Add(light);
        if (features.Probe is { } probe) ctx.Probes.Add(probe);
        if (features.Zone is { } zone) ctx.Zones.Add(zone);
        if (features.Trigger is { } trigger) ctx.Triggers.Add(trigger);

        void SpawnBody(AssetId mesh, AssetId material, (Vector3 Min, Vector3 Max) bounds, in Matrix4x4 transform, SurfaceMaterial surface)
        {
            var (components, at, turned, scaled) = DynamicPart(mesh, material, bounds.Min, bounds.Max, transform, surface, nodeContext);
            ctx.Spawns.Add(new LevelSpawn(name, default, at, turned, scaled, components, Tags: validatedTags, CastShadows: castShadows));
            AddDependency(ctx.Dependencies, mesh, AssetChannels.Render);
            AddDependency(ctx.Dependencies, material, AssetChannels.Render);
        }

        // 9. Named marker
        if (node.Marker is { Length: > 0 } markerRole)
        {
            var channels = explicitChannels ?? LevelChannelPreset.Script.ToChannels();
            if ((channels & AssetChannels.Logic) != 0)
            {
                ctx.Markers.Add(new LevelMarker(name, markerRole, worldPos, worldRot, validatedTags));
            }
        }

        // 10. Unity-style script binding
        if (node.Script is { } script)
        {
            var channels = explicitChannels ?? LevelChannelPreset.Script.ToChannels();
            if ((channels & AssetChannels.Logic) != 0)
            {
                if (string.IsNullOrWhiteSpace(script.Type))
                    throw new InvalidDataException($"{nodeContext}.script: \"type\" is required.");
                var slots = new Dictionary<string, LevelSlotValue>(StringComparer.Ordinal);
                foreach (var (slotName, slotElement) in script.Slots ?? [])
                {
                    slots[slotName] = ParseSlotValue(slotElement, $"{nodeContext}.script.slots.{slotName}", ctx);
                }

                ctx.Scripts.Add(new LevelScriptBinding(name, script.Type, worldPos, worldRot, slots, validatedTags));
            }
        }

        // 11. Sub-level (embedded = flattened into parent; streamed/procedural = soft reference)
        if (node.Sublevel is { } sub)
        {
            HandleSubLevel(sub, name, nodeContext, worldMatrix, worldPos, worldRot, validatedTags, ctx);
        }

        // Recurse into children
        var children = node.Children ?? [];
        for (var i = 0; i < children.Length; i++)
        {
            WalkNode(children[i], $"{name}/{i}", worldMatrix, worldPos, worldRot, worldScale, ctx);
        }
    }

    private void HandleSubLevel(
        LevelSubLevelSource sub,
        string name,
        string nodeContext,
        Matrix4x4 worldMatrix,
        Vector3 worldPos,
        Quaternion worldRot,
        string[]? tags,
        WalkContext ctx)
    {
        var hasLevel = !string.IsNullOrWhiteSpace(sub.Level);
        var hasGenerator = !string.IsNullOrWhiteSpace(sub.Generator);
        if (!hasLevel && !hasGenerator)
            throw new InvalidDataException($"{nodeContext}.sublevel: specify either \"level\" or \"generator\".");

        if (sub.Embedded == true)
        {
            if (!hasLevel)
                throw new InvalidDataException($"{nodeContext}.sublevel: procedural sub-levels cannot be embedded.");
            var embedded = CookSubLevelFile(sub.Level!, ctx.LevelKey, ctx.Directory, ctx.Aliases, nodeContext);
            var subBounds = embedded.Render.Geometry.Meshes.ToDictionary(b => b.Mesh, b => (b.Min, b.Max));
            foreach (var inst in embedded.Render.Geometry.Instances)
            {
                ctx.StaticInstances.Add(inst with { Transform = inst.Transform * worldMatrix });
                ctx.MeshBounds[inst.Mesh] = subBounds[inst.Mesh];
                AddDependency(ctx.Dependencies, inst.Mesh, AssetChannels.Render);
                AddDependency(ctx.Dependencies, inst.Material, AssetChannels.Render);
            }

            foreach (var col in embedded.Collision.Instances)
            {
                var transformed = col.Transform * worldMatrix;
                var localBounds = subBounds.TryGetValue(col.Mesh, out var mb) ? mb : (col.BoundsMin, col.BoundsMax);
                var (wMin, wMax) = ModelCooker.TransformBounds(localBounds, transformed);
                ctx.Colliders.Add(col with { Transform = transformed, BoundsMin = wMin, BoundsMax = wMax });
                AddDependency(ctx.Dependencies, col.Mesh, AssetChannels.Collision);
            }

            foreach (var light in embedded.Render.Lights)
            {
                ctx.Lights.Add(light with
                {
                    Name = $"{name}/{light.Name}",
                    Position = Vector3.Transform(light.Position, worldMatrix),
                    Direction = Vector3.Normalize(Vector3.Transform(light.Direction, worldRot)),
                });
            }

            foreach (var probe in embedded.Render.Probes)
            {
                ctx.Probes.Add(probe with
                {
                    Name = $"{name}/{probe.Name}",
                    Position = Vector3.Transform(probe.Position, worldMatrix),
                    Rotation = Quaternion.Normalize(worldRot * probe.Rotation),
                });
            }

            foreach (var spawn in embedded.Logic.Spawns)
            {
                ctx.Spawns.Add(spawn with
                {
                    Name = $"{name}/{spawn.Name}",
                    Position = Vector3.Transform(spawn.Position, worldMatrix),
                    Rotation = Quaternion.Normalize(worldRot * spawn.Rotation),
                });
                if (!spawn.Prefab.IsEmpty)
                    AddDependency(ctx.Dependencies, spawn.Prefab, AssetChannels.Render | AssetChannels.Collision | AssetChannels.Logic);
            }

            foreach (var marker in embedded.Logic.Markers)
            {
                ctx.Markers.Add(marker with
                {
                    Name = $"{name}/{marker.Name}",
                    Position = Vector3.Transform(marker.Position, worldMatrix),
                    Rotation = Quaternion.Normalize(worldRot * marker.Rotation),
                });
            }

            return;
        }

        // Streamed or procedural sub-level: soft reference only (NOT added to parent catalog dependencies).
        AssetId subId = default;
        if (hasLevel)
        {
            var expanded = ExpandAlias(sub.Level!, ctx.Aliases, nodeContext);
            if (TryResolveLevelFile(expanded, ctx.Directory) is { } filePath)
                subId = CookSubLevelFile(sub.Level!, ctx.LevelKey, ctx.Directory, ctx.Aliases, nodeContext).Id;
            else
                subId = ResolveSoftAssetId(expanded);
        }

        var lods = new List<LevelSubLevelLod>();
        foreach (var lod in sub.Lods ?? [])
        {
            if (string.IsNullOrWhiteSpace(lod.Level))
                throw new InvalidDataException($"{nodeContext}.sublevel.lods: each LOD requires a \"level\".");
            var expanded = ExpandAlias(lod.Level, ctx.Aliases, nodeContext);
            var lodId = TryResolveLevelFile(expanded, ctx.Directory) is not null
                ? CookSubLevelFile(lod.Level, ctx.LevelKey, ctx.Directory, ctx.Aliases, nodeContext).Id
                : ResolveSoftAssetId(expanded);
            lods.Add(new LevelSubLevelLod(lod.Distance, lodId));
        }

        var boundsMin = ToVector3(sub.BoundsMin, new Vector3(-16, -8, -16), $"{nodeContext}.sublevel.boundsMin");
        var boundsMax = ToVector3(sub.BoundsMax, new Vector3(16, 16, 16), $"{nodeContext}.sublevel.boundsMax");
        var loadDistance = sub.LoadDistance ?? 150f;
        var unloadDistance = sub.UnloadDistance ?? loadDistance * 1.2f;
        ctx.SubLevels.Add(new LevelSubLevel(
            name, subId, sub.Generator, sub.Seed ?? 0, worldPos, worldRot,
            boundsMin, boundsMax, loadDistance, unloadDistance, lods, tags));
    }

    private void BakePrefabStatic(
        PrefabData prefab,
        Matrix4x4 nodeWorldMatrix,
        AssetChannels channels,
        PhysicsBodyKind bodyKind,
        i32 materialIndex,
        bool anchor,
        bool castShadows,
        string[]? tags,
        WalkContext ctx)
    {
        var placements = new (Vector3 Position, Quaternion Rotation)[prefab.Entities.Count];
        for (var i = 0; i < prefab.Entities.Count; i++)
        {
            var entity = prefab.Entities[i];
            (Vector3 Position, Quaternion Rotation) parent =
                entity.Parent < 0 ? (Vector3.Zero, Quaternion.Identity) : placements[entity.Parent];
            var localPos = Vector3.Zero;
            var localRot = Quaternion.Identity;
            var localScale = Vector3.One;
            Renderable? renderable = null;

            foreach (var component in entity.Components)
            {
                if (component.Type == Position.ComponentTypeId)
                    localPos = ComponentTypes.Get<Position>().Read(component.Data).Value;
                else if (component.Type == Rotation.ComponentTypeId)
                    localRot = ComponentTypes.Get<Rotation>().Read(component.Data).Value;
                else if (component.Type == Scale.ComponentTypeId)
                    localScale = ComponentTypes.Get<Scale>().Read(component.Data).Value;
                else if (component.Type == Renderable.ComponentTypeId)
                    renderable = ComponentTypes.Get<Renderable>().Read(component.Data);
            }

            var entityPos = parent.Position + Vector3.Transform(localPos, parent.Rotation);
            var entityRot = Quaternion.Normalize(parent.Rotation * localRot);
            placements[i] = (entityPos, entityRot);

            if (renderable is not { } r || r.Mesh.IsEmpty) continue;
            var entityMatrix = Matrix4x4.CreateScale(localScale) *
                               Matrix4x4.CreateFromQuaternion(entityRot) *
                               Matrix4x4.CreateTranslation(entityPos) *
                               nodeWorldMatrix;
            var localBounds = GetMeshBounds(r.Mesh);
            if ((channels & AssetChannels.Render) != 0 && !r.Material.IsEmpty)
            {
                ctx.StaticInstances.Add(new StaticMeshInstance(r.Mesh, r.Material, entityMatrix, castShadows ? r.Shadows : ShadowCasting.Off));
                ctx.MeshBounds[r.Mesh] = localBounds;
                AddDependency(ctx.Dependencies, r.Mesh, AssetChannels.Render);
                AddDependency(ctx.Dependencies, r.Material, AssetChannels.Render);
            }

            if ((channels & AssetChannels.Collision) != 0)
            {
                var (worldMin, worldMax) = ModelCooker.TransformBounds(localBounds, entityMatrix);
                ctx.Colliders.Add(new LevelColliderInstance(
                    r.Mesh, entityMatrix, worldMin, worldMax, bodyKind, materialIndex, anchor, tags));
                AddDependency(ctx.Dependencies, r.Mesh, AssetChannels.Collision);
            }
        }
    }

    private LevelSlotValue ParseSlotValue(JsonElement element, string context, WalkContext ctx) => element.ValueKind switch
    {
        JsonValueKind.String => ParseStringSlot(element.GetString() ?? "", context, ctx),
        JsonValueKind.Number => new LevelSlotValue(LevelSlotKind.Number, Number: element.GetDouble()),
        JsonValueKind.True => new LevelSlotValue(LevelSlotKind.Bool, Flag: true),
        JsonValueKind.False => new LevelSlotValue(LevelSlotKind.Bool, Flag: false),
        JsonValueKind.Array => new LevelSlotValue(LevelSlotKind.Vector3, Vector: ReadVector3(element, context)),
        _ => throw new InvalidDataException($"{context}: unsupported slot value kind {element.ValueKind}."),
    };

    private LevelSlotValue ParseStringSlot(string text, string context, WalkContext ctx)
    {
        if (text.StartsWith('@'))
        {
            var id = ResolveAsset(text, ctx.LevelKey, ctx.Directory, ctx.Aliases, out var type);
            AddDependency(ctx.Dependencies, id, DefaultChannelsForType(type));
            return new LevelSlotValue(LevelSlotKind.Asset, Asset: id, Text: text);
        }

        if (text.StartsWith('#'))
            return new LevelSlotValue(LevelSlotKind.Node, Text: text[1..]);

        return new LevelSlotValue(LevelSlotKind.String, Text: text);
    }

    private CookedModel ResolveModel(
        string reference, string levelKey, string? directory, Dictionary<string, string> aliases, string context)
    {
        var expanded = ExpandAlias(reference, aliases, context);
        if (!ModelSources.IsModel(expanded))
            throw new InvalidDataException($"{context}: '{reference}' ({expanded}) is not a supported model file.");
        if (models is null || directory is null)
            throw new InvalidDataException(
                $"{context}: model '{expanded}' cannot be cooked because no source folder was provided.");
        return models.CookModel(Path.Combine(directory, expanded));
    }

    /// <summary>
    /// The entity that a part of a level is instead of fixed geometry when it is dynamic: a box around its mesh that
    /// rests until something touches it. Parts may overlap; they push each other apart once they wake.
    /// </summary>
    /// <exception cref="InvalidDataException">Physics has no body like it.</exception>
    public static (PrefabComponent[] Components, Vector3 Position, Quaternion Rotation, Vector3 Scale) DynamicPart(
        AssetId mesh, AssetId material, Vector3 min, Vector3 max, in Matrix4x4 transform, SurfaceMaterial surface, string context)
    {
        var half = (max - min) / 2;
        // A body turns around the middle of its box, and the mesh around its origin.
        if ((max + min).Length() / 2 > 0.05f * half.Length())
            throw new InvalidDataException($"{context}: a dynamic mesh needs its origin in its middle.");
        if (!Matrix4x4.Decompose(transform, out var scale, out var rotation, out var position))
            throw new InvalidDataException($"{context}: a dynamic mesh can't be sheared by the scale of what it is in.");
        return ([
            PrefabComponent.Of(new Renderable { Mesh = mesh, Material = material }),
            PrefabComponent.Of(new RigidBody { Type = BodyType.Dynamic, Shape = ColliderShape.Box, Size = half, Material = surface }),
            PrefabComponent.Of(new Velocity { Resting = true }),
        ], position, Quaternion.Normalize(rotation), scale);
    }

    /// <summary>The surface that bodies have for a physics material of a level: the one of the same name.</summary>
    /// <exception cref="InvalidDataException">There is none of that name.</exception>
    public static SurfaceMaterial SurfaceOf(string? material, string context) => material is not { Length: > 0 }
        ? SurfaceMaterial.Default
        : Enum.TryParse<SurfaceMaterial>(material, ignoreCase: true, out var surface)
            ? surface
            : throw new InvalidDataException(
                $"{context}: a dynamic body can't be of '{material}', only of {string.Join(", ", Enum.GetNames<SurfaceMaterial>())}.");

    /// <summary>The meshes of a model that become dynamic bodies, each with its surface.</summary>
    private Dictionary<AssetId, SurfaceMaterial> DynamicMeshes(LevelPhysicsSource? physics, CookedModel model, string context)
    {
        if (physics?.Body == PhysicsBodyKind.Dynamic)
        {
            var surface = SurfaceOf(physics.Material, context);
            return model.Scene.Meshes.ToDictionary(mesh => mesh.Mesh, _ => surface);
        }

        if (physics?.DynamicMeshes is not { Count: > 0 } wanted) return [];
        var meshes = model.Scene.Meshes.Select(mesh => mesh.Mesh).ToHashSet();
        var named = session.Entries.Where(entry => meshes.Contains(entry.Id)).ToLookup(entry => entry.Name, entry => entry.Id);
        Dictionary<AssetId, SurfaceMaterial> dynamic = [];
        foreach (var (name, surface) in wanted)
        {
            if (!named.Contains(name))
                throw new InvalidDataException($"{context}: the model has no mesh '{name}', only {string.Join(", ", named.Select(mesh => mesh.Key))}.");
            foreach (var mesh in named[name]) dynamic[mesh] = surface;
        }

        return dynamic;
    }

    private AssetId ResolveMaterial(string reference, WalkContext ctx, string context)
    {
        var id = ResolveAsset(reference, ctx.LevelKey, ctx.Directory, ctx.Aliases, out var type);
        return type == AssetType.Material
            ? id
            : throw new InvalidDataException($"{context}: material '{reference}' resolved to {type}, expected Material.");
    }

    private (AssetId Id, PrefabData? Data) ResolvePrefab(
        string reference, string levelKey, string? directory, Dictionary<string, string> aliases, string context)
    {
        var expanded = ExpandAlias(reference, aliases, context);
        if (expanded.EndsWith(PrefabSuffix, StringComparison.OrdinalIgnoreCase))
        {
            if (directory is null)
                throw new InvalidDataException(
                    $"{context}: prefab file '{expanded}' cannot be cooked without a source folder.");
            var full = Path.GetFullPath(Path.Combine(directory, expanded));
            if (!File.Exists(full))
                throw new InvalidDataException($"{context}: prefab file '{expanded}' does not exist.");
            if (_cookedPrefabs.TryGetValue(full, out var cached)) return cached;

            var prefabKey = Path.GetFileName(full)[..^PrefabSuffix.Length].ToLowerInvariant();
            var id = _prefabCooker.Cook(full, prefabKey);
            var entry = session.Entries.Single(e => e.Id == id);
            var blob = entry.Blobs.Single(b => (b.Channel & AssetChannels.Logic) != 0);
            var data = MemoryPackSerializer.Deserialize<PrefabData>(ReadBlob(session.Store, blob))
                       ?? throw new InvalidDataException($"{context}: cooked prefab '{prefabKey}' is empty.");
            return _cookedPrefabs[full] = (id, data);
        }

        var existingId = ResolveAsset(reference, levelKey, directory, aliases, out var type);
        if (type != AssetType.Prefab)
            throw new InvalidDataException($"{context}: prefab '{reference}' resolved to {type}, expected Prefab.");
        return (existingId, null);
    }

    private CookedLevel CookSubLevelFile(
        string reference, string levelKey, string? directory, Dictionary<string, string> aliases, string context)
    {
        var expanded = ExpandAlias(reference, aliases, context);
        var full = TryResolveLevelFile(expanded, directory)
                   ?? throw new InvalidDataException($"{context}: sub-level file '{expanded}' does not exist.");
        if (_cookedSubLevels.TryGetValue(full, out var cached)) return cached;
        if (!_activeLevels.Add(full))
            throw new InvalidDataException($"Level {levelKey}: cyclic sub-level reference through {full}.");
        try
        {
            var subKey = Path.GetFileName(full)[..^LevelSuffix.Length].ToLowerInvariant();
            using var stream = File.OpenRead(full);
            var cooked = CookCore(stream, subKey, Path.GetDirectoryName(full));
            return _cookedSubLevels[full] = cooked;
        }
        finally
        {
            _activeLevels.Remove(full);
        }
    }

    private static string? TryResolveLevelFile(string expanded, string? directory)
    {
        if (directory is null || !expanded.EndsWith(LevelSuffix, StringComparison.OrdinalIgnoreCase)) return null;
        var full = Path.GetFullPath(Path.Combine(directory, expanded));
        return File.Exists(full) ? full : null;
    }

    private AssetId ResolveAsset(
        string reference, string levelKey, string? directory, Dictionary<string, string> aliases, out AssetType type)
    {
        var expanded = ExpandAlias(reference, aliases, $"Level {levelKey}");

        // Model file with sub-part: "cube.obj#mesh/Cube" or "@cube#mesh/Cube"
        var hash = expanded.IndexOf('#');
        if (hash > 0 && ModelSources.IsModel(expanded[..hash]))
        {
            if (models is null || directory is null)
                throw new InvalidDataException(
                    $"Level {levelKey} names the model file in '{reference}', but no source folder was given.");
            var partId = models.Resolve(Path.Combine(directory, expanded[..hash]), expanded[(hash + 1)..]);
            type = FindAssetType(partId) ?? AssetType.None;
            return partId;
        }

        // Whole model file: "hall.obj"
        if (ModelSources.IsModel(expanded))
        {
            var model = ResolveModel(expanded, levelKey, directory, aliases, $"Level {levelKey}");
            type = AssetType.Level;
            return model.Level;
        }

        // Material file: "../Materials/wet-wood.material.json"
        if (MaterialCooker.IsMaterial(expanded) && models is not null)
        {
            type = AssetType.Material;
            return models.CookMaterial(expanded, directory);
        }

        // Prefab file: "../Props/lamp-post.prefab.json"
        if (expanded.EndsWith(PrefabSuffix, StringComparison.OrdinalIgnoreCase))
        {
            var (prefabId, _) = ResolvePrefab(expanded, levelKey, directory, aliases, $"Level {levelKey}");
            type = AssetType.Prefab;
            return prefabId;
        }

        // Sub-level file: "room.level.json"
        if (expanded.EndsWith(LevelSuffix, StringComparison.OrdinalIgnoreCase))
        {
            var cooked = CookSubLevelFile(expanded, levelKey, directory, aliases, $"Level {levelKey}");
            type = AssetType.Level;
            return cooked.Id;
        }

        // Published catalog key or raw 32-hex AssetId
        var id = ResolveSoftAssetId(expanded);
        type = FindAssetType(id)
               ?? throw new InvalidDataException(
                   $"Level {levelKey} refers to '{reference}' ({id}), which is not in the catalog.");
        return id;
    }

    private static AssetId ResolveSoftAssetId(string reference) =>
        reference.Length == 32 && reference.All(char.IsAsciiHexDigit)
            ? AssetId.Parse(reference)
            : AssetId.FromKey(reference);

    private static string ExpandAlias(string reference, Dictionary<string, string> aliases, string context)
    {
        if (!reference.StartsWith('@')) return reference;
        var hash = reference.IndexOf('#');
        var alias = hash < 0 ? reference[1..] : reference[1..hash];
        var suffix = hash < 0 ? "" : reference[hash..];
        if (!aliases.TryGetValue(alias, out var target))
            throw new InvalidDataException($"{context}: unknown asset alias '@{alias}'. Declare it in \"assets\" or \"preload\".");
        return target + suffix;
    }

    private AssetType? FindAssetType(AssetId id)
    {
        var sessionEntry = session.Entries.FirstOrDefault(e => e.Id == id);
        if (sessionEntry is not null) return sessionEntry.Type;
        return known.TryGetValue(id, out var published) ? published : null;
    }

    private (Vector3 Min, Vector3 Max) GetMeshBounds(AssetId meshId) =>
        models is not null && models.TryGetMeshBounds(meshId, out var bounds)
            ? bounds
            : (new Vector3(-0.5f), new Vector3(0.5f));

    /// <summary>
    /// What a node adds to its level besides geometry and entities, from its source and its place in the world. Editors
    /// preview with this, so what they show is what a cook makes of it.
    /// </summary>
    /// <param name="node">A node as in the level source; its children are ignored.</param>
    /// <param name="resolveTexture">The asset a cubemap reference names.</param>
    /// <exception cref="InvalidDataException">The node would not cook.</exception>
    public static LevelNodeFeatures ReadFeatures(JsonObject node, Vector3 position, Quaternion rotation, Vector3 scale,
        Func<string, AssetId> resolveTexture)
    {
        var source = ReadSource<LevelNodeSource>(node, "Node");
        var name = source.Name ?? "";
        var context = $"Node '{name}'";
        return FeaturesOf(source, name, context, position, rotation, scale, ParseChannels(source.Channels, context),
            source.Tags, resolveTexture);
    }

    /// <summary>The level-wide environment a cook makes of a level source's <c>environment</c>.</summary>
    /// <inheritdoc cref="ReadFeatures"/>
    public static LevelEnvironment ReadEnvironment(JsonObject environment, Func<string, AssetId> resolveTexture) =>
        ConvertEnvironment(ReadSource<LevelEnvironmentSource>(environment, "Environment"), "Level", resolveTexture)!;

    /// <summary>The materials a level source declares under <c>physicsMaterials</c>.</summary>
    /// <exception cref="InvalidDataException">They would not cook.</exception>
    public static IReadOnlyList<PhysicsMaterialData> ReadPhysicsMaterials(JsonObject materials) =>
        ConvertPhysicsMaterials(ReadSource<Dictionary<string, PhysicsMaterialSource>>(materials, "Physics materials"), "Level");

    private static List<PhysicsMaterialData> ConvertPhysicsMaterials(Dictionary<string, PhysicsMaterialSource>? materials, string context)
    {
        List<PhysicsMaterialData> converted = [];
        foreach (var (name, material) in materials ?? [])
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException($"{context}: physics material name must not be empty.");
            converted.Add(new PhysicsMaterialData(name, material.Density ?? 1000f, material.Friction ?? 0.5f,
                material.Restitution ?? 0.1f, material.BondStrength ?? 0f));
        }

        return converted;
    }

    private static T ReadSource<T>(JsonObject source, string context)
    {
        try
        {
            return source.Deserialize<T>(SourceOptions) ?? throw new InvalidDataException($"{context} is empty.");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{context}: {e.Message}", e);
        }
    }

    private static LevelNodeFeatures FeaturesOf(LevelNodeSource node, string name, string context, Vector3 position,
        Quaternion rotation, Vector3 scale, AssetChannels? channels, string[]? tags, Func<string, AssetId> resolveTexture)
    {
        var visual = ((channels ?? LevelChannelPreset.Visual.ToChannels()) & AssetChannels.Render) != 0;
        LevelLight? light = null;
        if (visual && node.Light is { } l)
        {
            light = new LevelLight(
                name,
                l.Type ?? LevelLightKind.Point,
                position,
                Vector3.Normalize(Vector3.Transform(-Vector3.UnitZ, rotation)),
                ToVector3(l.Color, Vector3.One, $"{context}.light.color"),
                l.Intensity ?? 3f,
                l.Radius ?? 10f,
                l.CastShadows ?? true,
                l.Motion is { } m
                    ? new LevelLightMotion(m.Kind, m.Radius ?? 0f, m.Speed ?? 1f, m.Phase ?? 0f, m.BobAmplitude ?? 0f,
                        m.IntensityAmplitude ?? 0f)
                    : null,
                tags);
        }

        LevelProbe? probe = null;
        if (visual && node.Probe is { } p)
        {
            var size = ToVector3(p.Size, new Vector3(10, 6, 10), $"{context}.probe.size");
            probe = new LevelProbe(name, position, rotation, size * scale, p.BlendDistance ?? 1f, p.Priority ?? 0,
                p.Cubemap is { Length: > 0 } cubemap ? resolveTexture(cubemap) : default, tags);
        }

        LevelZone? zone = null;
        if (visual && node.Zone is { } z)
        {
            var size = ToVector3(z.Size, new Vector3(10, 6, 10), $"{context}.zone.size");
            zone = new LevelZone(name, position, rotation, size * scale, z.BlendDistance ?? 2f, z.Priority ?? 0,
                ConvertEnvironment(z.ToEnvironmentSource(), $"{context}.zone", resolveTexture) ?? new LevelEnvironment(), tags);
        }

        LevelTriggerVolume? trigger = null;
        if (node.Trigger is { } t &&
            ((channels ?? LevelChannelPreset.Trigger.ToChannels()) & (AssetChannels.Collision | AssetChannels.Logic)) != 0)
        {
            // A node with a mood zone and a trigger is one volume, unless the trigger has its own size.
            var size = ToVector3(t.Size ?? node.Zone?.Size, new Vector3(4, 4, 4), $"{context}.trigger.size");
            trigger = new LevelTriggerVolume(name, position, rotation, size * scale, tags, EffectsOf(t, rotation, context));
        }

        return new LevelNodeFeatures(channels, light, probe, zone, trigger);
    }

    private static LevelEnvironment? ConvertEnvironment(
        LevelEnvironmentSource? env, string context, Func<string, AssetId> resolveTexture)
    {
        if (env is null) return null;

        var skyCubemap = env.Sky?.Cubemap is { Length: > 0 } cubemap ? resolveTexture(cubemap) : default;
        return new LevelEnvironment(
            Sun: env.Sun is { } s ? new LevelSun(s.TimeOfDay, s.SunriseHeading) : null,
            Sky: env.Sky is { } sk ? new LevelSky(sk.Enabled, sk.Brightness, skyCubemap) : null,
            Fog: env.Fog is { } f
                ? new LevelFog(
                    f.Enabled, f.Density, f.Height, f.Falloff,
                    f.Color is null ? null : ToVector3(f.Color, Vector3.One, $"{context}.environment.fog.color"),
                    f.Anisotropy, f.Distance, f.SunStrength, f.LampStrength, f.SkyStrength,
                    f.StartDistance, f.FadeDistance, f.TemporalBlend, f.BeamSaturation)
                : null,
            ColorGrading: env.ColorGrading is { } cg ? new LevelColorGrading(cg.Exposure, cg.ToneMapper) : null,
            AutoExposure: env.AutoExposure is { } ae
                ? new LevelAutoExposure(ae.Enabled, ae.Strength, ae.Compensation, ae.Least, ae.Most, ae.BrightenSeconds, ae.DarkenSeconds)
                : null,
            Bloom: env.Bloom is { } b
                ? new LevelBloom(b.Enabled, b.Strength, b.Threshold, b.Knee, b.Spread, b.Levels, b.Damping)
                : null,
            IndirectLighting: env.IndirectLighting is { } il
                ? new LevelIndirectLighting(il.Enabled, il.Radius, il.Thickness, il.SliceCount, il.StepCount, il.AoStrength, il.IndirectStrength)
                : null,
            AmbientColor: env.AmbientColor is null
                ? null
                : ToVector3(env.AmbientColor, Vector3.Zero, $"{context}.environment.ambientColor"));
    }

    private static AssetChannels? ParseChannels(JsonElement? element, string context)
    {
        if (element is not { } value || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString() ?? "";
            if (Enum.TryParse<LevelChannelPreset>(text, ignoreCase: true, out var preset))
                return preset.ToChannels();
            if (Enum.TryParse<AssetChannels>(text, ignoreCase: true, out var channel) && channel != AssetChannels.None)
                return channel;
            throw new InvalidDataException(
                $"{context}.channels: unknown channel preset '{text}'. Use one of: {string.Join(", ", Enum.GetNames<LevelChannelPreset>())}.");
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            var combined = AssetChannels.None;
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException($"{context}.channels: channel array entries must be strings.");
                var name = item.GetString() ?? "";
                if (Enum.TryParse<AssetChannels>(name, ignoreCase: true, out var channel) && channel != AssetChannels.None)
                    combined |= channel;
                else if (Enum.TryParse<LevelChannelPreset>(name, ignoreCase: true, out var preset))
                    combined |= preset.ToChannels();
                else
                    throw new InvalidDataException($"{context}.channels: unknown channel '{name}'.");
            }

            if (combined == AssetChannels.None)
                throw new InvalidDataException($"{context}.channels: channel array must not be empty.");
            return combined;
        }

        throw new InvalidDataException($"{context}.channels: expected a preset name string or an array of channel names.");
    }

    private static i32 ResolvePhysicsMaterial(string? name, Dictionary<string, i32> indices, string context)
    {
        if (string.IsNullOrWhiteSpace(name)) return -1;
        if (!indices.TryGetValue(name, out var index))
            throw new InvalidDataException(
                $"{context}.physics.material: unknown physics material '{name}'. Declare it in \"physicsMaterials\".");
        return index;
    }

    private static void ValidateAlias(string alias, string target, string context)
    {
        if (string.IsNullOrWhiteSpace(alias) || alias.Contains('@') || alias.Contains('#'))
            throw new InvalidDataException($"{context}: invalid alias '{alias}'.");
        if (string.IsNullOrWhiteSpace(target))
            throw new InvalidDataException($"{context}: alias '{alias}' has an empty target.");
    }

    private static AssetChannels DefaultChannelsForType(AssetType type) => type switch
    {
        AssetType.Mesh => AssetChannels.Render | AssetChannels.Collision,
        AssetType.Material or AssetType.Texture or AssetType.Shader => AssetChannels.Render,
        AssetType.Prefab => AssetChannels.Render | AssetChannels.Collision | AssetChannels.Logic,
        _ => AssetChannels.All,
    };

    private static void AddDependency(Dictionary<AssetId, AssetChannels> dependencies, AssetId id, AssetChannels channels)
    {
        if (id.IsEmpty || channels == AssetChannels.None) return;
        dependencies[id] = dependencies.GetValueOrDefault(id) | channels;
    }

    private static Vector3 ToVector3(f32[]? values, Vector3 fallback, string context) => values switch
    {
        null => fallback,
        [var x, var y, var z] => new Vector3(x, y, z),
        _ => throw new InvalidDataException($"{context}: expected 3 numbers, got {values.Length}."),
    };

    private static Vector3 ReadVector3(JsonElement element, string context)
    {
        var values = new f32[3];
        var count = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (count == 3 || item.ValueKind != JsonValueKind.Number)
                throw new InvalidDataException($"{context}: expected an array of 3 numbers.");
            values[count++] = item.GetSingle();
        }

        if (count != 3)
            throw new InvalidDataException($"{context}: expected an array of 3 numbers.");
        return new Vector3(values[0], values[1], values[2]);
    }

    /// <summary>3 numbers = [yaw, pitch, roll] in degrees; 4 numbers = quaternion [x, y, z, w].</summary>
    private static Quaternion ToRotation(f32[]? values, string context) => values switch
    {
        null => Quaternion.Identity,
        [var yaw, var pitch, var roll] => Quaternion.CreateFromYawPitchRoll(
            f32.DegreesToRadians(yaw), f32.DegreesToRadians(pitch), f32.DegreesToRadians(roll)),
        [var x, var y, var z, var w] => Quaternion.Normalize(new Quaternion(x, y, z, w)),
        _ => throw new InvalidDataException($"{context}: expected 3 Euler degrees [yaw, pitch, roll] or 4 quaternion numbers."),
    };

    private static u8[] ReadBlob(IBlobStore store, AssetBlob blob)
    {
        using var stream = store.OpenRead(blob.Hash)
                           ?? throw new InvalidDataException($"Blob {blob.Hash} is missing from the store.");
        var bytes = new u8[blob.Size];
        stream.ReadExactly(bytes);
        return bytes;
    }

    // --- JSON source DTOs ---

    private sealed record LevelSource(
        Dictionary<string, string>? Assets = null,
        Dictionary<string, string>? Preload = null,
        Dictionary<string, PhysicsMaterialSource>? PhysicsMaterials = null,
        LevelEnvironmentSource? Environment = null,
        LevelNodeSource[]? Nodes = null);

    private sealed record PhysicsMaterialSource(
        f32? Density = null,
        f32? Friction = null,
        f32? Restitution = null,
        f32? BondStrength = null);

    private sealed record LevelEnvironmentSource(
        LevelSunSource? Sun = null,
        LevelSkySource? Sky = null,
        LevelFogSource? Fog = null,
        LevelColorGradingSource? ColorGrading = null,
        LevelAutoExposureSource? AutoExposure = null,
        LevelBloomSource? Bloom = null,
        LevelIndirectLightingSource? IndirectLighting = null,
        f32[]? AmbientColor = null);

    private sealed record LevelSunSource(f32? TimeOfDay = null, f32? SunriseHeading = null);
    private sealed record LevelSkySource(bool? Enabled = null, f32? Brightness = null, string? Cubemap = null);

    private sealed record LevelFogSource(
        bool? Enabled = null,
        f32? Density = null,
        f32? Height = null,
        f32? Falloff = null,
        f32[]? Color = null,
        f32? Anisotropy = null,
        f32? Distance = null,
        f32? SunStrength = null,
        f32? LampStrength = null,
        f32? SkyStrength = null,
        f32? StartDistance = null,
        f32? FadeDistance = null,
        f32? TemporalBlend = null,
        f32? BeamSaturation = null);

    private sealed record LevelColorGradingSource(f32? Exposure = null, LevelToneMapper? ToneMapper = null);

    private sealed record LevelAutoExposureSource(
        bool? Enabled = null,
        f32? Strength = null,
        f32? Compensation = null,
        f32? Least = null,
        f32? Most = null,
        f32? BrightenSeconds = null,
        f32? DarkenSeconds = null);

    private sealed record LevelBloomSource(
        bool? Enabled = null,
        f32? Strength = null,
        f32? Threshold = null,
        f32? Knee = null,
        f32? Spread = null,
        i32? Levels = null,
        f32? Damping = null);

    private sealed record LevelIndirectLightingSource(
        bool? Enabled = null,
        f32? Radius = null,
        f32? Thickness = null,
        u32? SliceCount = null,
        u32? StepCount = null,
        f32? AoStrength = null,
        f32? IndirectStrength = null);

    private sealed record LevelNodeSource(
        string? Name = null,
        f32[]? Position = null,
        f32[]? Rotation = null,
        f32[]? Scale = null,
        JsonElement? Channels = null,
        string[]? Tags = null,
        string? Model = null,
        Dictionary<string, string>? Materials = null,
        string? Mesh = null,
        string? Material = null,
        string? Prefab = null,
        Dictionary<string, JsonElement>? Components = null,
        Dictionary<string, JsonElement>? Overrides = null,
        LevelLightSource? Light = null,
        LevelProbeSource? Probe = null,
        LevelZoneSource? Zone = null,
        LevelTriggerSource? Trigger = null,
        string? Marker = null,
        LevelScriptSource? Script = null,
        LevelSubLevelSource? Sublevel = null,
        LevelPhysicsSource? Physics = null,
        bool? CastShadows = null,
        LevelNodeSource[]? Children = null);

    private sealed record LevelLightMotionSource(
        LevelLightMotionKind Kind = LevelLightMotionKind.None,
        f32? Radius = null,
        f32? Speed = null,
        f32? Phase = null,
        f32? BobAmplitude = null,
        f32? IntensityAmplitude = null);

    private sealed record LevelLightSource(
        LevelLightKind? Type = null,
        f32[]? Color = null,
        f32? Intensity = null,
        f32? Radius = null,
        bool? CastShadows = null,
        LevelLightMotionSource? Motion = null);

    private sealed record LevelProbeSource(
        f32[]? Size = null,
        f32? BlendDistance = null,
        i32? Priority = null,
        string? Cubemap = null);

    private sealed record LevelZoneSource(
        f32[]? Size = null,
        f32? BlendDistance = null,
        i32? Priority = null,
        LevelEnvironmentSource? Environment = null,
        LevelSunSource? Sun = null,
        LevelSkySource? Sky = null,
        LevelFogSource? Fog = null,
        LevelColorGradingSource? ColorGrading = null,
        LevelAutoExposureSource? AutoExposure = null,
        LevelBloomSource? Bloom = null,
        LevelIndirectLightingSource? IndirectLighting = null,
        f32[]? AmbientColor = null)
    {
        public LevelEnvironmentSource? ToEnvironmentSource() => Environment ?? new LevelEnvironmentSource(
            Sun, Sky, Fog, ColorGrading, AutoExposure, Bloom, IndirectLighting, AmbientColor);
    }

    /// <summary><c>gravity</c> and <c>wind</c> turn with the node, so a room on its side falls towards its own floor.</summary>
    private sealed record LevelTriggerSource(
        f32[]? Size = null,
        f32[]? Gravity = null,
        f32[]? Wind = null,
        f32? Drag = null,
        bool Delete = false,
        i32 Priority = 0);

    private static LevelVolumeEffects? EffectsOf(LevelTriggerSource trigger, Quaternion rotation, string context)
    {
        if (trigger is { Gravity: null, Wind: null, Drag: null, Delete: false }) return null;
        if (trigger.Drag < 0) throw new InvalidDataException($"{context}.trigger.drag is negative.");
        return new LevelVolumeEffects(Turned(trigger.Gravity, "gravity"), Turned(trigger.Wind, "wind"), trigger.Drag,
            trigger.Delete, trigger.Priority);

        Vector3? Turned(f32[]? source, string name) => source is null
            ? null
            : Vector3.Transform(ToVector3(source, Vector3.Zero, $"{context}.trigger.{name}"), rotation);
    }

    private sealed record LevelScriptSource(string? Type = null, Dictionary<string, JsonElement>? Slots = null);

    private sealed record LevelSubLevelLodSource(f32 Distance, string? Level = null);

    private sealed record LevelSubLevelSource(
        string? Level = null,
        bool? Embedded = null,
        string? Generator = null,
        u64? Seed = null,
        f32[]? BoundsMin = null,
        f32[]? BoundsMax = null,
        f32? LoadDistance = null,
        f32? UnloadDistance = null,
        LevelSubLevelLodSource[]? Lods = null);

    private sealed record LevelPhysicsSource(
        PhysicsBodyKind? Body = null,
        string? Material = null,
        bool? Anchor = null,
        string? Collider = null,
        Dictionary<string, SurfaceMaterial>? DynamicMeshes = null);
}

/// <summary>What a level node adds besides geometry and entities; see <see cref="LevelCooker.ReadFeatures"/>.</summary>
/// <param name="Channels">What the node says about its channels; null if each part has its default.</param>
public readonly record struct LevelNodeFeatures(
    AssetChannels? Channels, LevelLight? Light, LevelProbe? Probe, LevelZone? Zone, LevelTriggerVolume? Trigger);
