using System.Numerics;

namespace Engine.Common.Physics;

/// <summary>
/// Tuning for a <see cref="PhysicsWorld"/>. The defaults follow Box2D v3 where it has an equivalent; lengths are metres.
/// </summary>
public sealed record PhysicsSettings
{
    public Vector3 Gravity { get; init; } = new(0, -9.81f, 0);

    /// <summary>Solver substeps per <see cref="PhysicsWorld.Step"/>. More makes stacks stiffer and costs linearly.</summary>
    public i32 Substeps { get; init; } = 4;

    /// <summary>
    /// The longest substep, in seconds: a longer <see cref="PhysicsWorld.Step"/> takes more than <see cref="Substeps"/>,
    /// so a slow tick solves as stiffly as 60 Hz does with Box2D's 4 substeps; the cluster's 20 ms tick takes 5. Both sides of a synced
    /// world step the same lengths, so they take the same substeps.
    /// </summary>
    public f32 MaxSubstep { get; init; } = 1 / 240f;

    /// <summary>How stiff contacts push apart overlapping bodies, in Hz; capped at a quarter of the substep rate.</summary>
    public f32 ContactHertz { get; init; } = 30;

    public f32 ContactDampingRatio { get; init; } = 10;

    /// <summary>The fastest bodies are pushed apart when they overlap, in m/s. Limits the pop after a deep overlap.</summary>
    public f32 MaxPushOutSpeed { get; init; } = 3;

    /// <summary>Overlap that is tolerated, so resting contacts don't flicker.</summary>
    public f32 LinearSlop { get; init; } = 0.005f;

    /// <summary>Contacts are made this far before bodies touch, plus whatever they can move in the step.</summary>
    public f32 SpeculativeDistance { get; init; } = 0.02f;

    /// <summary>Resting bodies are kept in the grid with this much room, so small moves don't re-sort them.</summary>
    public f32 BoundsMargin { get; init; } = 0.1f;

    /// <summary>Below this approach speed (m/s) nothing bounces, so resting things don't jitter.</summary>
    public f32 RestitutionThreshold { get; init; } = 1;

    /// <summary>A contact that pushes while bodies approach faster than this (m/s) is an impact; see <see cref="PhysicsWorld.Impacts"/>.</summary>
    public f32 ImpactSpeed { get; init; } = 1;

    public f32 MaxLinearSpeed { get; init; } = 400;

    /// <summary>
    /// A body slower than this (m/s, turning counted at its farthest point) counts as resting. So does one that gets
    /// nowhere: within this speed times <see cref="TimeToSleep"/> of one place. A piece that trembles in a pile then
    /// doesn't keep the pile awake.
    /// </summary>
    public f32 SleepSpeed { get; init; } = 0.05f;

    /// <summary>How long a whole island must rest before it falls asleep, in seconds.</summary>
    public f32 TimeToSleep { get; init; } = 0.5f;

    /// <summary>Edge length of the grid that holds static and sleeping bodies.</summary>
    public f32 GridCellSize { get; init; } = 4;

    public void Validate()
    {
        if (Substeps < 1) throw new ArgumentOutOfRangeException(nameof(Substeps), Substeps, "At least one substep.");
        if (!(MaxSubstep > 0)) throw new ArgumentOutOfRangeException(nameof(MaxSubstep), MaxSubstep, "Must be positive.");
        if (GridCellSize <= 0) throw new ArgumentOutOfRangeException(nameof(GridCellSize), GridCellSize, "Must be positive.");
        if (SpeculativeDistance < LinearSlop)
            throw new ArgumentOutOfRangeException(nameof(SpeculativeDistance), SpeculativeDistance, "Must be at least LinearSlop.");
    }
}
