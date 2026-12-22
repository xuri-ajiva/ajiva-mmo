using System.Buffers.Binary;
using System.Numerics;
using Common.Physics;
using MemoryPack;

namespace Common.Assets;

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
    /// <param name="wanted">Takes the world bounds (min, max) of an instance or a streamed level; null takes all.</param>
    /// <exception cref="AssetLoadException">The level or one of its meshes can't be loaded.</exception>
    /// <exception cref="InvalidDataException">The asset isn't a level, or a blob is broken.</exception>
    public static async Task<LevelColliderSet> LoadAsync(IAssetSource assets, string levelName,
        Func<Vector3, Vector3, bool>? wanted = null, CancellationToken token = default)
    {
        var root = LevelAssetId(levelName);
        List<LevelColliderSet> sets = [await LoadOneAsync(assets, root, wanted: wanted, token: token)];
        List<string> problems = [];
        HashSet<AssetId> failed = [];
        for (var i = 0; i < sets.Count; i++)
        {
            foreach (var streamed in sets[i].Streamed)
            {
                var (min, max) = streamed.WorldBounds;
                if (wanted?.Invoke(min, max) == false) continue;
                try
                {
                    sets.Add(await LoadOneAsync(assets, root, streamed, wanted, token));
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
    /// <param name="root">The level the world was started with.</param>
    /// <param name="streamed">Load this one, which is streamed into it, instead.</param>
    /// <inheritdoc cref="LoadAsync"/>
    public static async Task<LevelColliderSet> LoadOneAsync(IAssetSource assets, AssetId root, StreamedLevel? streamed = null,
        Func<Vector3, Vector3, bool>? wanted = null, CancellationToken token = default)
    {
        var id = streamed?.Level ?? root;
        var closure = await assets.LoadAsync(id, 0, AssetChannels.Collision, token: token);
        var entries = closure.Assets.ToDictionary(asset => asset.Id);
        if (!entries.TryGetValue(id, out var level) || level.Type != AssetType.Level)
            throw new InvalidDataException($"Asset {id} is not a level.");

        var data = MemoryPackSerializer.Deserialize<LevelCollisionData>(await ReadAsync(assets, level, token))
                   ?? throw new InvalidDataException($"Level {level.Name} has an empty collision blob.");
        if (streamed is { Placement: var placement })
            data = data with
            {
                Instances = [.. data.Instances.Select(placement.Place)],
                Triggers = [.. data.Triggers.Select(trigger => placement.Place(trigger) with { Name = $"{streamed.Name}/{trigger.Name}" })],
            };

        var meshes = new Dictionary<AssetId, u8[]>();
        foreach (var instance in data.Instances)
        {
            if (meshes.ContainsKey(instance.Mesh) || !entries.TryGetValue(instance.Mesh, out var mesh)) continue;
            if (mesh.Blobs.Any(blob => blob.Channel == AssetChannels.Collision))
                meshes[instance.Mesh] = await ReadAsync(assets, mesh, token);
        }

        var built = Build(data, id => meshes.GetValueOrDefault(id), wanted, closure.Revision);
        return built with { ClosureAssets = entries.Keys.ToHashSet(), Streamed = StreamedLevel.In(data.SubLevels, root, streamed) };
    }

    /// <param name="collisionBlob">A mesh's collision blob, or null when it has none.</param>
    public static LevelColliderSet Build(LevelCollisionData data, Func<AssetId, u8[]?> collisionBlob,
        Func<Vector3, Vector3, bool>? wanted = null, u64 revision = 0)
    {
        var colliders = new List<StaticCollider>();
        var shapes = new Dictionary<(AssetId, Vector3), TriangleMeshShape>();
        var parsed = new Dictionary<AssetId, (Vector3[] Positions, u32[] Indices)?>();
        var skipped = 0;
        foreach (var instance in data.Instances)
        {
            if (instance.BodyKind == PhysicsBodyKind.Dynamic || wanted?.Invoke(instance.BoundsMin, instance.BoundsMax) == false)
            {
                // Dynamic instances move, so they are entities, not level geometry.
                skipped++;
                continue;
            }

            if (!parsed.TryGetValue(instance.Mesh, out var mesh))
            {
                mesh = collisionBlob(instance.Mesh) is { } blob ? Parse(blob) : null;
                parsed[instance.Mesh] = mesh;
            }

            if (mesh is not var (positions, indices))
            {
                skipped++;
                continue;
            }

            var material = MaterialOf(data, instance.MaterialIndex);
            if (Matrix4x4.Decompose(instance.Transform, out var scale, out var rotation, out var translation))
            {
                if (!shapes.TryGetValue((instance.Mesh, scale), out var shape))
                {
                    shape = Shape(positions, indices, p => p * scale);
                    shapes[(instance.Mesh, scale)] = shape;
                }

                colliders.Add(new StaticCollider(shape, new RigidTransform(translation, Quaternion.Normalize(rotation)),
                    material, instance.Mesh.ToString()));
            }
            else
            {
                // Sheared: the whole transform goes into the vertices.
                var transform = instance.Transform;
                colliders.Add(new StaticCollider(Shape(positions, indices, p => Vector3.Transform(p, transform)),
                    RigidTransform.Identity, material, instance.Mesh.ToString()));
            }
        }

        return new LevelColliderSet(colliders, skipped, revision) 
        {
            Triggers = data.Triggers, Volumes = [.. data.Triggers.Select(VolumeOf).OfType<PhysicsVolume>()],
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
        };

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

    private static TriangleMeshShape Shape(Vector3[] positions, u32[] indices, Func<Vector3, Vector3> place)
    {
        var placed = new Vector3[positions.Length];
        for (var i = 0; i < placed.Length; i++) placed[i] = place(positions[i]);
        return new TriangleMeshShape(placed, indices);
    }

    private static PhysicsMaterial MaterialOf(LevelCollisionData data, i32 index)
    {
        if ((u32)index >= (u32)data.Materials.Count) return SurfaceMaterials.Get(SurfaceMaterial.Stone);
        var m = data.Materials[index];
        return new PhysicsMaterial(m.Friction, m.Restitution, m.Density);
    }

    private static async Task<u8[]> ReadAsync(IAssetSource assets, AssetEntry entry, CancellationToken token)
    {
        var blob = entry.Blobs.FirstOrDefault(blob => blob.Channel == AssetChannels.Collision);
        if (blob.Hash == default) throw new InvalidDataException($"Asset {entry.Name} has no collision blob.");
        await using var stream = assets.Blobs.OpenRead(blob.Hash)
                                 ?? throw new AssetLoadException($"Blob {blob.Hash} of {entry.Name} is not in the cache.");
        var bytes = new u8[blob.Size];
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }
}

/// <param name="Skipped">Instances left out: dynamic, outside the wanted area, or without a collision mesh.</param>
public sealed record LevelColliderSet(IReadOnlyList<StaticCollider> Colliders, i32 Skipped, u64 Revision)
{
    /// <summary>All of the level's, with or without an effect on bodies.</summary>
    public IReadOnlyList<LevelTriggerVolume> Triggers { get; init; } = [];

    /// <summary>What the triggers with an effect do.</summary>
    public IReadOnlyList<PhysicsVolume> Volumes { get; init; } = [];

    /// <summary>Assets in the collision closure that produced this set (the level plus its referenced collision meshes).</summary>
    public IReadOnlySet<AssetId> ClosureAssets { get; init; } = new HashSet<AssetId>();

    /// <summary>The levels it streams, whether they are in this set too or not.</summary>
    public IReadOnlyList<StreamedLevel> Streamed { get; init; } = [];

    /// <summary>Streamed levels that are missing, and why.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    /// <summary>Everything in the sets, at the revision of the first.</summary>
    public static LevelColliderSet Combine(IReadOnlyList<LevelColliderSet> sets) => sets is [var only] ? only :
        new([.. sets.SelectMany(set => set.Colliders)], sets.Sum(set => set.Skipped), sets[0].Revision)
        {
            Triggers = [.. sets.SelectMany(set => set.Triggers)],
            Volumes = [.. sets.SelectMany(set => set.Volumes)],
            ClosureAssets = sets.SelectMany(set => set.ClosureAssets).ToHashSet(),
            Streamed = [.. sets.SelectMany(set => set.Streamed)],
            Problems = [.. sets.SelectMany(set => set.Problems)],
        };
}
