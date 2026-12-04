using System.Numerics;
using MemoryPack;

namespace Common.Assets;

/// <param name="Transform">Model to world, row vectors (System.Numerics convention), in metres.</param>
[MemoryPackable]
public readonly partial record struct StaticMeshInstance(AssetId Mesh, AssetId Material, Matrix4x4 Transform);

/// <summary>
/// The blob of a level asset for now: a flat list of mesh instances, so the renderer needs no scene graph. Replaced by
/// prefab data (entities with components) in step A5 of the asset plan.
/// </summary>
[MemoryPackable]
public sealed partial record StaticScene(IReadOnlyList<StaticMeshInstance> Instances);
