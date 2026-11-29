using MemoryPack;

namespace Common.Networking;

/// <summary>Identifies a prefab in the <see cref="Common.Assets.AssetRegistry"/>.</summary>
[MemoryPackable]
public partial record struct PrefabId(u32 Id);
