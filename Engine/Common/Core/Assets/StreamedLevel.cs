using System.Numerics;
using Engine.Common.Core.Assets.Generation;

namespace Engine.Common.Core.Assets;

/// <summary>What a world is started with: a level, and the seed of what is generated anew for each world.</summary>
/// <param name="Seed">The cluster manager's, so that all servers and clients of a cluster generate the same.</param>
public readonly record struct WorldRoot(AssetId Level, u64 Seed)
{
    public static WorldRoot Of(string levelName, u64 seed) => new(LevelColliders.LevelAssetId(levelName), seed);
}

/// <summary>
/// Where a level is that is part of another one. Its assets describe it in its own space; the <c>Place</c> methods give
/// what it is in the space of the other.
/// </summary>
public readonly record struct LevelPlacement(Vector3 Position, Quaternion Rotation, Vector3 Scale)
{
    public Matrix4x4 Matrix => Matrix4x4.CreateScale(Scale) * Matrix4x4.CreateFromQuaternion(Rotation) *
                               Matrix4x4.CreateTranslation(Position);

    public Vector3 Place(Vector3 point) => Position + Vector3.Transform(point * Scale, Rotation);

    public Quaternion Place(Quaternion rotation) => Quaternion.Normalize(Rotation * rotation);

    public LevelPlacement Place(LevelPlacement inner) =>
        new(Place(inner.Position), Place(inner.Rotation), Scale * inner.Scale);

    /// <summary>The world-aligned box around a box of the level.</summary>
    public (Vector3 Min, Vector3 Max) Place(Vector3 min, Vector3 max)
    {
        var center = Place((min + max) / 2);
        var half = Vector3.Abs((max - min) / 2 * Scale);
        var reach = Vector3.Abs(Vector3.Transform(new Vector3(half.X, 0, 0), Rotation)) +
                    Vector3.Abs(Vector3.Transform(new Vector3(0, half.Y, 0), Rotation)) +
                    Vector3.Abs(Vector3.Transform(new Vector3(0, 0, half.Z), Rotation));
        return (center - reach, center + reach);
    }

    public LevelLight Place(LevelLight light) =>
        light with { Position = Place(light.Position), Direction = Vector3.Transform(light.Direction, Rotation) };

    public LevelProbe Place(LevelProbe probe) =>
        probe with { Position = Place(probe.Position), Rotation = Place(probe.Rotation), Size = probe.Size * Scale };

    public LevelZone Place(LevelZone zone) =>
        zone with { Position = Place(zone.Position), Rotation = Place(zone.Rotation), Size = zone.Size * Scale };

    public LevelSpawn Place(LevelSpawn spawn) =>
        spawn with { Position = Place(spawn.Position), Rotation = Place(spawn.Rotation), Scale = spawn.Scale * Scale };

    public LevelColliderInstance Place(LevelColliderInstance collider)
    {
        var (min, max) = Place(collider.BoundsMin, collider.BoundsMax);
        return collider with { Transform = collider.Transform * Matrix, BoundsMin = min, BoundsMax = max };
    }

    public LevelTriggerVolume Place(LevelTriggerVolume trigger) => trigger with
    {
        Position = Place(trigger.Position), Rotation = Place(trigger.Rotation), Size = trigger.Size * Scale,
        Effects = trigger.Effects is not { } effects ? null : effects with
        {
            Gravity = Turned(effects.Gravity), Wind = Turned(effects.Wind),
        },
    };

    private Vector3? Turned(Vector3? direction) =>
        direction is { } vector ? Vector3.Transform(vector, Rotation) : null;
}

/// <summary>
/// A level that is streamed into another one, at its place in the world. Two are equal if the same level is at the same
/// place, so a new revision of the outer level can be told from the one before by what it streams.
/// </summary>
/// <param name="Name">With the names of the levels it is in, such as <c>Capital/Harbour</c>.</param>
/// <param name="Seed">What it is generated from, if it is.</param>
/// <param name="BoundsMin">In its own space, as <paramref name="BoundsMax"/>.</param>
/// <param name="Outer">The streamed level it is in; null if that is the one a world was started with.</param>
public sealed record StreamedLevel(string Name, AssetId Level, u64 Seed, LevelPlacement Placement, Vector3 BoundsMin, Vector3 BoundsMax,
    f32 LoadDistance, f32 UnloadDistance, StreamedLevel? Outer)
{
    /// <summary>The world-aligned box around it.</summary>
    public (Vector3 Min, Vector3 Max) WorldBounds => Placement.Place(BoundsMin, BoundsMax);

    /// <summary>Whether it is there with the level it is in, however far away, and whatever its bounds say.</summary>
    public bool IsAlwaysThere => f32.IsPositiveInfinity(LoadDistance);

    /// <summary>From a place in the world to the nearest one inside its bounds; 0 in there.</summary>
    public f32 DistanceTo(Vector3 place)
    {
        var center = Placement.Place((BoundsMin + BoundsMax) / 2);
        var half = Vector3.Abs((BoundsMax - BoundsMin) / 2 * Placement.Scale);
        var local = Vector3.Transform(place - center, Quaternion.Conjugate(Placement.Rotation));
        return Vector3.Max(Vector3.Abs(local) - half, Vector3.Zero).Length();
    }

    /// <summary>
    /// The levels that a level streams, at their places in the world. Leaves out those that would be in themselves.
    /// </summary>
    /// <param name="outer">The streamed level that names them; null if it is that of <paramref name="root"/>.</param>
    public static IReadOnlyList<StreamedLevel> In(IReadOnlyList<LevelSubLevel>? levels, WorldRoot root, StreamedLevel? outer = null)
    {
        if (levels is null || levels.Count == 0) return [];
        List<StreamedLevel> placed = [];
        foreach (var level in levels)
        {
            if (level.Level.IsEmpty || level.Level == root.Level || IsIn(level.Level, outer)) continue;
            var placement = new LevelPlacement(level.Position, level.Rotation, level.Scale);
            var name = outer is null ? level.Name : $"{outer.Name}/{level.Name}";
            var seed = level.UsesWorldSeed ? GeneratorRandom.Mix(root.Seed, AssetId.FromKey(name).Lo) : level.Seed;
            placed.Add(new StreamedLevel(
                name, level.Level, seed, outer?.Placement.Place(placement) ?? placement,
                level.BoundsMin, level.BoundsMax, level.LoadDistance, Math.Max(level.LoadDistance, level.UnloadDistance), outer));
        }

        return placed;
    }

    private static bool IsIn(AssetId level, StreamedLevel? outer)
    {
        for (; outer is not null; outer = outer.Outer)
            if (outer.Level == level) return true;
        return false;
    }
}
