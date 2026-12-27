using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Engine.Common.Core.Ecs;
using Engine.Interception;
using MemoryPack;

namespace Engine.Common.Core.Assets.Generation;

/// <summary>Which parts of placed geometry things collide with.</summary>
public enum GeneratedCollision : u8
{
    None,
    All,

    /// <summary>Those the prefab gives a body.</summary>
    Bodies,
}

/// <summary>
/// What a <see cref="LevelGenerator"/> puts into a level, in the level's own space, and what each consumer of a level
/// reads of it, as if it had been cooked.
/// </summary>
[ExcludeFromInterception]
public sealed class GeneratedLevel
{
    private readonly record struct Piece(GeneratorShape Shape, AssetId Material, Vector3 Position, Quaternion Rotation, Vector3 Scale,
        GeneratedCollision Collision, bool CastShadows);

    private readonly Dictionary<AssetId, GeneratorShape> _shapes;
    private readonly List<Piece> _pieces = [];
    private readonly List<LevelLight> _lights = [];
    private readonly List<LevelProbe> _probes = [];
    private readonly List<LevelSpawn> _spawns = [];
    private readonly List<LevelMarker> _markers = [];

    private GeneratedLevel(GeneratorData data) => _shapes = data.Shapes.ToDictionary(shape => shape.Asset);

    /// <exception cref="InvalidDataException">This process doesn't have the generator, or its data doesn't fit it.</exception>
    public static GeneratedLevel Of(GeneratorData data, u64 seed)
    {
        var level = new GeneratedLevel(data);
        LevelGenerators.Get(data.Generator).Generate(new GeneratorInput(data), new GeneratorRandom(seed), level);
        return level;
    }

    /// <summary>The level an <see cref="AssetType.Generator"/> asset makes, whose blob is in <paramref name="blobs"/>.</summary>
    /// <inheritdoc cref="Of(GeneratorData, u64)"/>
    public static GeneratedLevel Of(AssetEntry entry, IBlobStore blobs, u64 seed)
    {
        if (entry is not { Type: AssetType.Generator, Blobs: [var blob] })
            throw new InvalidDataException($"Asset {entry.Name} is not a level generator.");
        return Of(MemoryPackSerializer.Deserialize<GeneratorData>(BlobContent.Read(blobs, blob))
                  ?? throw new InvalidDataException($"The generator {entry.Name} is empty."), seed);
    }

    public i32 PieceCount => _pieces.Count;
    public IReadOnlyList<LevelLight> Lights => _lights;
    public IReadOnlyList<LevelProbe> Probes => _probes;
    public IReadOnlyList<LevelSpawn> Spawns => _spawns;
    public IReadOnlyList<LevelMarker> Markers => _markers;

    /// <summary>Places fixed geometry.</summary>
    /// <param name="geometry">What is in a slot for <see cref="GeneratorSlotKind.Geometry"/>.</param>
    /// <param name="material">For a mesh; a prefab has its own.</param>
    public void Place(AssetId geometry, Vector3 position, Quaternion rotation, Vector3 scale,
        GeneratedCollision collision = GeneratedCollision.All, AssetId material = default, bool castShadows = true)
    {
        if (!_shapes.TryGetValue(geometry, out var shape))
            throw new InvalidDataException($"Asset {geometry} is in none of the generator's slots for geometry.");
        if (material.IsEmpty && shape.Parts is [{ Material.IsEmpty: true }])
            throw new InvalidDataException($"The mesh {geometry} has no material here; a prefab brings its own.");
        _pieces.Add(new Piece(shape, material, position, rotation, scale, collision, castShadows));
    }

    /// <summary>Places a mesh so that it fills a box, however large it is by itself.</summary>
    /// <param name="block">The slot for one geometry that it is in.</param>
    public void Box(GeneratorInput input, SlotField block, AssetId material, Vector3 middle, Vector3 size,
        GeneratedCollision collision = GeneratedCollision.All, bool castShadows = true)
    {
        var geometry = input.One(block);
        var (min, max) = input.BoundsOf(geometry);
        var scale = input.ScaleTo(geometry, size);
        Place(geometry, middle - (min + max) / 2 * scale, Quaternion.Identity, scale, collision, material, castShadows);
    }

    /// <summary>Has the server of the region make entities of a prefab.</summary>
    /// <param name="prefab">What is in a slot for <see cref="GeneratorSlotKind.Entities"/>.</param>
    public void Spawn(string name, AssetId prefab, Vector3 position, Quaternion rotation) =>
        _spawns.Add(new LevelSpawn(name, prefab, position, rotation, Vector3.One, []));

    public void Light(string name, Vector3 position, Vector3 color, f32 intensity, f32 radius, bool castShadows = true) =>
        _lights.Add(new LevelLight(name, LevelLightKind.Point, position, -Vector3.UnitY, color, intensity, radius, castShadows));

    /// <summary>The renderer has room for few of these: only the rooms that matter should get one.</summary>
    public void Probe(string name, Vector3 position, Vector3 size, f32 blendDistance, i32 priority = 0,
        bool skipsInside = false) =>
        _probes.Add(new LevelProbe(name, position, Quaternion.Identity, size, blendDistance, priority, SkipsInside: skipsInside));

    public void Marker(string name, string role, Vector3 position, Quaternion rotation) =>
        _markers.Add(new LevelMarker(name, role, position, rotation));

    public LevelRenderData Render()
    {
        List<StaticMeshInstance> instances = [];
        Dictionary<AssetId, StaticMeshBounds> meshes = [];
        foreach (var (piece, part, place) in Parts())
        {
            var material = part.Material.IsEmpty ? piece.Material : part.Material;
            if (material.IsEmpty) continue;
            instances.Add(new StaticMeshInstance(part.Mesh, material, part.Transform * place, piece.CastShadows ? part.Shadows : ShadowCasting.Off));
            meshes.TryAdd(part.Mesh, new StaticMeshBounds(part.Mesh, part.BoundsMin, part.BoundsMax));
        }

        return new LevelRenderData(new StaticScene(instances, [.. meshes.Values]), null, _lights, _probes, [], []);
    }

    public LevelCollisionData Collision()
    {
        List<LevelColliderInstance> colliders = [];
        foreach (var (piece, part, place) in Parts())
        {
            if (piece.Collision == GeneratedCollision.None || (piece.Collision == GeneratedCollision.Bodies && !part.IsBody)) continue;
            var (min, max) = part.BoundsIn(place);
            colliders.Add(new LevelColliderInstance(part.Mesh, part.Transform * place, min, max));
        }

        return new LevelCollisionData([], colliders, []);
    }

    public LevelLogicData Logic() => new(_spawns, _markers, [], new Dictionary<string, AssetId>(), []);

    /// <summary>
    /// The same in every process that generated the same: servers and clients log it, so that a difference can be found.
    /// Of what the generator decided, not of the matrices made of it, whose last bits may differ.
    /// </summary>
    public string Fingerprint()
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8);
        foreach (var piece in _pieces)
        {
            Write(piece.Shape.Asset);
            Write(piece.Material);
            Write(piece.Position);
            Write(piece.Rotation);
            Write(piece.Scale);
            Write((piece.Collision, piece.CastShadows));
        }

        foreach (var light in _lights)
        {
            Write(light.Position);
            Write(light.Color);
            Write(new Vector2(light.Intensity, light.Radius));
        }

        foreach (var probe in _probes)
        {
            Write(probe.Position);
            Write(probe.Size);
        }

        foreach (var spawn in _spawns)
        {
            Write(spawn.Prefab);
            Write(spawn.Position);
            Write(spawn.Rotation);
        }

        writer.Flush();
        return BlobHash.Compute(bytes.GetBuffer().AsSpan(0, (i32)bytes.Length)).ToString()[..12];

        void Write<T>(T value) where T : unmanaged => writer.Write(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in value)));
    }

    private IEnumerable<(Piece Piece, GeneratorPart Part, Matrix4x4 Place)> Parts()
    {
        foreach (var piece in _pieces)
        {
            var place = new LevelPlacement(piece.Position, piece.Rotation, piece.Scale).Matrix;
            foreach (var part in piece.Shape.Parts) yield return (piece, part, place);
        }
    }
}
