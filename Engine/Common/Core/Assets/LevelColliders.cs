using System.Buffers.Binary;
using System.Numerics;
using Engine.Common.Core.Assets.Generation;
using Engine.Common.Physics;
using MemoryPack;

namespace Engine.Common.Core.Assets;

/// <summary>A static body of a level's geometry, in world space.</summary>
public readonly record struct StaticCollider(Shape Shape, RigidTransform Transform, PhysicsMaterial Material, string Mesh);

/// <summary>
/// Turns a level's collision blob into static bodies: each collider instance becomes a triangle mesh, scaled into the
/// shape and placed by its rotation and position. Server workers and, later, client physics build the same bodies.
/// </summary>
public static class LevelColliders
{
    /// <summary>The asset a level name stands for, as clients load it.</summary>
    public static AssetId LevelAssetId(string levelName) => AssetId.FromKey($"{levelName.ToLowerInvariant()}/level");

    /// <summary>A level with all levels it streams, for one who keeps the whole area loaded, such as a server its region.</summary>
    /// <param name="wanted">
    /// Takes the world bounds (min, max) of an instance, or of a level that is streamed by distance; null takes all.
    /// </param>
    /// <exception cref="AssetLoadException">The level or one of its meshes can't be loaded.</exception>
    /// <exception cref="InvalidDataException">The asset isn't a level, or a blob is broken.</exception>
    public static async Task<LevelColliderSet> LoadAsync(IAssetSource assets, WorldRoot root,
        Func<Vector3, Vector3, bool>? wanted = null, CancellationToken token = default)
    {
        // A level can be there many times, and building a shape is most of the work.
        Dictionary<BlobHash, CollisionMesh> meshes = [];
        List<LevelColliderSet> sets = [await LoadOneAsync(assets, root, null, wanted, meshes, token)];
        List<string> problems = [];
        HashSet<AssetId> failed = [];
        for (var i = 0; i < sets.Count; i++)
        {
            foreach (var streamed in sets[i].Streamed)
            {
                var (min, max) = streamed.WorldBounds;
                if (!streamed.IsAlwaysThere && wanted?.Invoke(min, max) == false) continue;
                try
                {
                    sets.Add(await LoadOneAsync(assets, root, streamed, wanted, meshes, token));
                }
                catch (Exception e) when (e is AssetLoadException or InvalidDataException)
                {
                    problems.Add($"{streamed.Name}: {e.Message}");
                    failed.Add(streamed.Level);
                }
            }
        }

        var all = LevelColliderSet.Combine(sets);
        return all with { Problems = problems, ClosureAssets = all.ClosureAssets.Union(failed).ToHashSet() };
    }

    /// <summary>A level without those it streams; <see cref="LevelColliderSet.Streamed"/> names them.</summary>
    /// <param name="streamed">Load this one, which is streamed into it, instead.</param>
    /// <inheritdoc cref="LoadAsync"/>
    public static Task<LevelColliderSet> LoadOneAsync(IAssetSource assets, WorldRoot root, StreamedLevel? streamed = null,
        Func<Vector3, Vector3, bool>? wanted = null, CancellationToken token = default) =>
        LoadOneAsync(assets, root, streamed, wanted, [], token);

    /// <param name="loaded">The meshes that are there already; gets the others.</param>
    private static async Task<LevelColliderSet> LoadOneAsync(IAssetSource assets, WorldRoot root, StreamedLevel? streamed,
        Func<Vector3, Vector3, bool>? wanted, Dictionary<BlobHash, CollisionMesh> loaded, CancellationToken token)
    {
        var id = streamed?.Level ?? root.Level;
        var closure = await assets.LoadAsync(id, 0, AssetChannels.Collision, token: token);
        var entries = closure.Assets.ToDictionary(asset => asset.Id);
        if (!entries.TryGetValue(id, out var level) || level.Type is not (AssetType.Level or AssetType.Generator))
            throw new InvalidDataException($"Asset {id} is not a level.");

        var generated = level.Type == AssetType.Generator ? GeneratedLevel.Of(level, assets.Blobs, streamed?.Seed ?? root.Seed) : null;
        var data = generated?.Collision() ?? MemoryPackSerializer.Deserialize<LevelCollisionData>(Read(assets, level))
                   ?? throw new InvalidDataException($"Level {level.Name} has an empty collision blob.");
        if (streamed is { Placement: var placement })
            data = data with
            {
                Instances = [.. data.Instances.Select(placement.Place)],
                Triggers = [.. data.Triggers.Select(trigger => placement.Place(trigger) with { Name = $"{streamed.Name}/{trigger.Name}" })],
            };

        var meshes = new Dictionary<AssetId, CollisionMesh>();
        foreach (var instance in data.Instances)
        {
            if (meshes.ContainsKey(instance.Mesh) || !entries.TryGetValue(instance.Mesh, out var mesh)) continue;
            var blob = mesh.Blobs.FirstOrDefault(blob => blob.Channel == AssetChannels.Collision);
            if (blob.Hash == default) continue;
            if (!loaded.TryGetValue(blob.Hash, out var known))
                loaded[blob.Hash] = known = new CollisionMesh(BlobContent.Read(assets.Blobs, blob));
            meshes[instance.Mesh] = known;
        }

        var built = Build(data, meshes.GetValueOrDefault, wanted, closure.Revision);
        return built with
        {
            ClosureAssets = entries.Keys.ToHashSet(), Streamed = StreamedLevel.In(data.SubLevels, root, streamed),
            Generated = generated is null ? [] : [$"{streamed?.Name ?? level.Name} ({generated.Fingerprint()})"],
        };
    }

    /// <param name="collisionBlob">A mesh's collision blob, or null when it has none.</param>
    public static LevelColliderSet Build(LevelCollisionData data, Func<AssetId, u8[]?> collisionBlob,
        Func<Vector3, Vector3, bool>? wanted = null, u64 revision = 0)
    {
        Dictionary<AssetId, CollisionMesh?> meshes = [];
        return Build(data, id =>
        {
            if (!meshes.TryGetValue(id, out var mesh))
                meshes[id] = mesh = collisionBlob(id) is { } blob ? new CollisionMesh(blob) : null;
            return mesh;
        }, wanted, revision);
    }

    private static LevelColliderSet Build(LevelCollisionData data, Func<AssetId, CollisionMesh?> meshOf,
        Func<Vector3, Vector3, bool>? wanted, u64 revision)
    {
        var colliders = new List<StaticCollider>();
        var skipped = 0;
        foreach (var instance in data.Instances)
        {
            if (instance.BodyKind == PhysicsBodyKind.Dynamic || wanted?.Invoke(instance.BoundsMin, instance.BoundsMax) == false)
            {
                // Dynamic instances move, so they are entities, not level geometry.
                skipped++;
                continue;
            }

            if (meshOf(instance.Mesh) is not { } mesh)
            {
                skipped++;
                continue;
            }

            var material = MaterialOf(data, instance.MaterialIndex);
            if (Matrix4x4.Decompose(instance.Transform, out var scale, out var rotation, out var translation))
            {
                colliders.Add(new StaticCollider(mesh.Scaled(scale), new RigidTransform(translation, Quaternion.Normalize(rotation)),
                    material, instance.Mesh.ToString()));
            }
            else
            {
                // Sheared: the whole transform goes into the vertices.
                var transform = instance.Transform;
                colliders.Add(new StaticCollider(mesh.Placed(p => Vector3.Transform(p, transform)),
                    RigidTransform.Identity, material, instance.Mesh.ToString()));
            }
        }

        return new LevelColliderSet(colliders, skipped, revision) 
        {
            Triggers = data.Triggers, Volumes = [.. data.Triggers.Select(VolumeOf).OfType<PhysicsVolume>()],
            Matrix = data.IgnoredLayers is { Count: > 0 } ignored ? new CollisionMatrix(ignored) : CollisionMatrix.All,
        };
    }

    /// <summary>What a trigger does to bodies, or null when it only watches.</summary>
    private static PhysicsVolume? VolumeOf(LevelTriggerVolume trigger) => trigger.Effects is not { } effects
        ? null
        : new PhysicsVolume(new RigidTransform(trigger.Position, Quaternion.Normalize(trigger.Rotation)), Vector3.Abs(trigger.Size) / 2)
        {
            Gravity = effects.Gravity,
            Wind = effects.Wind ?? Vector3.Zero,
            Drag = effects.Drag ?? (effects.Wind is null ? null : DefaultWindDrag),
            Discards = effects.Delete,
            Priority = effects.Priority,
            Layers = LayersOf(trigger),
        };

    public static LayerMask LayersOf(LevelTriggerVolume trigger) =>
        trigger.Layers is { } layers ? LayerMask.Of([.. layers]) : LayerMask.All;

    /// <summary>Drag of a volume that has wind and doesn't say how hard it pushes: most of its speed after two seconds.</summary>
    private const f32 DefaultWindDrag = 1;

    /// <summary>The positions and indices of a collision blob (<see cref="CollisionBlobHeader"/>).</summary>
    public static (Vector3[] Positions, u32[] Indices) Parse(ReadOnlySpan<u8> blob)
    {
        var header = CollisionBlobHeader.Read(blob, (u64)blob.Length);
        var positions = new Vector3[header.VertexCount];
        var source = blob[(i32)header.PositionOffset..];
        for (var v = 0; v < positions.Length; v++)
        {
            var p = source[(v * 12)..];
            positions[v] = new Vector3(BinaryPrimitives.ReadSingleLittleEndian(p), BinaryPrimitives.ReadSingleLittleEndian(p[4..]),
                BinaryPrimitives.ReadSingleLittleEndian(p[8..]));
        }

        var indices = new u32[header.IndexCount];
        source = blob[(i32)header.IndexOffset..];
        for (var i = 0; i < indices.Length; i++) indices[i] = BinaryPrimitives.ReadUInt32LittleEndian(source[(i * 4)..]);
        return (positions, indices);
    }

    /// <summary>A collision blob and the shapes made of it.</summary>
    internal sealed class CollisionMesh(u8[] blob)
    {
        private readonly (Vector3[] Positions, u32[] Indices) _mesh = Parse(blob);
        private readonly Dictionary<Vector3, TriangleMeshShape> _scaled = [];

        /// <summary>The same shape every time for the same scale.</summary>
        public TriangleMeshShape Scaled(Vector3 scale)
        {
            if (!_scaled.TryGetValue(scale, out var shape)) _scaled[scale] = shape = Placed(p => p * scale);
            return shape;
        }

        public TriangleMeshShape Placed(Func<Vector3, Vector3> place)
        {
            var placed = new Vector3[_mesh.Positions.Length];
            for (var i = 0; i < placed.Length; i++) placed[i] = place(_mesh.Positions[i]);
            return new TriangleMeshShape(placed, _mesh.Indices);
        }
    }

    private static PhysicsMaterial MaterialOf(LevelCollisionData data, i32 index)
    {
        if ((u32)index >= (u32)data.Materials.Count) return SurfaceMaterials.Get(SurfaceMaterial.Stone);
        var m = data.Materials[index];
        var surface = Enum.TryParse<SurfaceMaterial>(m.Name, ignoreCase: true, out var named) ? named : SurfaceMaterial.Default;
        return new PhysicsMaterial(m.Friction, m.Restitution, m.Density, surface);
    }

    private static u8[] Read(IAssetSource assets, AssetEntry entry)
    {
        var blob = entry.Blobs.FirstOrDefault(blob => blob.Channel == AssetChannels.Collision);
        if (blob.Hash == default) throw new InvalidDataException($"Asset {entry.Name} has no collision blob.");
        return BlobContent.Read(assets.Blobs, blob);
    }
}

/// <param name="Skipped">Instances left out: dynamic, outside the wanted area, or without a collision mesh.</param>
public sealed record LevelColliderSet(IReadOnlyList<StaticCollider> Colliders, i32 Skipped, u64 Revision)
{
    /// <summary>All of the level's, with or without an effect on bodies.</summary>
    public IReadOnlyList<LevelTriggerVolume> Triggers { get; init; } = [];

    /// <summary>Which layers collide. Levels streamed into another one go by that one's.</summary>
    public CollisionMatrix Matrix { get; init; } = CollisionMatrix.All;

    /// <summary>What the triggers with an effect do.</summary>
    public IReadOnlyList<PhysicsVolume> Volumes { get; init; } = [];

    /// <summary>Assets in the collision closure that produced this set (the level plus its referenced collision meshes).</summary>
    public IReadOnlySet<AssetId> ClosureAssets { get; init; } = new HashSet<AssetId>();

    /// <summary>The levels it streams, whether they are in this set too or not.</summary>
    public IReadOnlyList<StreamedLevel> Streamed { get; init; } = [];

    /// <summary>Streamed levels that are missing, and why.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    /// <summary>
    /// The generated levels in it, with their fingerprints (<see cref="GeneratedLevel.Fingerprint"/>) for a log.
    /// </summary>
    public IReadOnlyList<string> Generated { get; init; } = [];

    /// <summary>Everything in the sets, at the revision of the first.</summary>
    public static LevelColliderSet Combine(IReadOnlyList<LevelColliderSet> sets) => sets is [var only] ? only :
        new([.. sets.SelectMany(set => set.Colliders)], sets.Sum(set => set.Skipped), sets[0].Revision)
        {
            Triggers = [.. sets.SelectMany(set => set.Triggers)],
            Volumes = [.. sets.SelectMany(set => set.Volumes)],
            Matrix = sets[0].Matrix,
            ClosureAssets = sets.SelectMany(set => set.ClosureAssets).ToHashSet(),
            Streamed = [.. sets.SelectMany(set => set.Streamed)],
            Problems = [.. sets.SelectMany(set => set.Problems)],
            Generated = [.. sets.SelectMany(set => set.Generated)],
        };
}
