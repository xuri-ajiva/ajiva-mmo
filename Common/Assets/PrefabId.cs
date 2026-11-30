using MemoryPack;

namespace Common.Assets;

/// <summary>Identifies a prefab in the <see cref="AssetRegistry"/>.</summary>
[MemoryPackable]
public partial record struct PrefabId(u32 Id);
