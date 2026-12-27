using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Server.GameServer;

namespace AimArena.Server;

/// <summary>
/// Drops targets into the arena. Knows nothing about players and shots, so that another server than theirs can do it.
/// </summary>
public sealed class TargetSpawner(NServerEcs world, Random random)
{
    /// <summary>At the same time.</summary>
    private const i32 MaxTargets = 24;

    private const f32 SecondsBetween = 0.45f;

    private f32 _wait;

    /// <summary>What it drops, each as often as its weight says. Nothing until there are some.</summary>
    public IReadOnlyList<(PrefabData Prefab, f32 Weight)> Targets { get; set; } = [];

    /// <param name="area">Where they start.</param>
    public void Tick(f32 deltaTime, LevelTriggerVolume area)
    {
        _wait -= deltaTime;
        if (_wait > 0 || Targets.Count == 0) return;
        _wait = SecondsBetween;
        var there = 0;
        foreach (var _ in world.Query(world.Store<ArenaTarget>())) there++;
        if (there >= MaxTargets) return;

        var place = new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle()) - new Vector3(0.5f);
        Drop(Pick(), area.Position + Vector3.Transform(place * area.Size, area.Rotation));
    }

    public EntityId Drop(PrefabData prefab, Vector3 at)
    {
        // Another server's part of the world.
        world.ChunkFor(new Position(at), out var outside);
        if (outside) return EntityId.Invalid;
        var turned = Quaternion.CreateFromYawPitchRoll(random.NextSingle() * MathF.Tau, random.NextSingle() * MathF.Tau, 0);
        var entities = PrefabSpawner.Spawn(world, prefab, at, turned, world.GroupAt(at));
        foreach (var entity in entities) world.Place(entity);
        return entities[0];
    }

    private PrefabData Pick()
    {
        var left = random.NextSingle() * Targets.Sum(target => target.Weight);
        foreach (var (prefab, weight) in Targets)
            if ((left -= weight) < 0) return prefab;
        return Targets[^1].Prefab;
    }
}
