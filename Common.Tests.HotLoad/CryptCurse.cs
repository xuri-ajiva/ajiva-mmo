using Common.Ecs;

namespace Common.Tests.HotLoad;

[EcsComponent(Sync = ComponentSync.Clients | ComponentSync.Workers)]
public partial struct CryptCurse
{
    public i32 Stacks;
    public f32 Strength;
}
