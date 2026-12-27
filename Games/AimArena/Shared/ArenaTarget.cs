using Engine.Common.Core.Ecs;

namespace AimArena;

/// <summary>What a target is made of; decides how it breaks.</summary>
public enum TargetKind : u8
{
    Crate,
    Stone,
    Glass,
    Glowing,
}

/// <summary>Something to shoot at. It has as much life as its <see cref="Health"/>.</summary>
[EcsComponent(Sync = ComponentSync.Clients | ComponentSync.Workers)]
public partial struct ArenaTarget
{
    public TargetKind Kind;

    /// <summary>For whoever breaks it, however much others did before.</summary>
    public i32 Points;
}
