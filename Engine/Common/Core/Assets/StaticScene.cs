using System.Numerics;
using Engine.Common.Core.Ecs;
using MemoryPack;

namespace Engine.Common.Core.Assets;

/// <param name="Transform">Model to world, row vectors (System.Numerics convention), in metres.</param>
[MemoryPackable]
public readonly partial record struct StaticMeshInstance(AssetId Mesh, AssetId Material, Matrix4x4 Transform,
    ShadowCasting Shadows = ShadowCasting.On);

/// <summary>The model-space box of a mesh the level uses, so a placeholder can stand in until the mesh is loaded.</summary>
[MemoryPackable]
public readonly partial record struct StaticMeshBounds(AssetId Mesh, Vector3 Min, Vector3 Max);

/// <summary>
/// The blob of a level asset for now: a flat list of mesh instances, so the renderer needs no scene graph. Replaced by
/// prefab data (entities with components) in step A5 of the asset plan.
/// </summary>
/// <param name="Meshes">One entry per distinct mesh in <paramref name="Instances"/>.</param>
[MemoryPackable]
public sealed partial record StaticScene(IReadOnlyList<StaticMeshInstance> Instances,
    IReadOnlyList<StaticMeshBounds> Meshes);
