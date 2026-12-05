namespace Common.Ecs;

/// <summary>A world that prefabs and other data can create entities in.</summary>
public interface IGameWorld
{
    EntityId CreateEntity();
    void SetComponent<T>(EntityId id, T component) where T : struct, IComponent;
}
