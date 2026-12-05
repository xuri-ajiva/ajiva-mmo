using System.Numerics;
using Common.Ecs;

namespace Common.Assets;

public sealed record Prefab(string Name, PrefabData Data);

// PROTOTYPE: prefabs are defined in code and numbered in registration order, so every process has to register the
// same ones in the same order. They move into the catalog, addressed by AssetId (A5c).
public static class AssetRegistry
{
    public static readonly Dictionary<PrefabId, Prefab> Prefabs = [];

    static AssetRegistry()
    {
        Register("RotatingBox", new PrefabData([
            new PrefabEntity(-1, [
                PrefabComponent.Of(new Scale { Value = Vector3.One }),
                PrefabComponent.Of(new Velocity { Angular = Vector3.UnitZ }),
                PrefabComponent.Of(new EntityType { TypeId = 1 }),
            ]),
        ]));
    }

    public static PrefabId Register(string name, PrefabData data)
    {
        var prefabId = new PrefabId((u32)Prefabs.Count);
        Prefabs[prefabId] = new Prefab(name, data);
        return prefabId;
    }
}
