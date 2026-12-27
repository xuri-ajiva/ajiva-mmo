using System.Numerics;
using MemoryPack;

namespace Engine.Common.Core.Assets;

/// <summary>
/// One joint in a <see cref="SkeletonData"/> hierarchy, stored in topological order so parents precede children.
/// </summary>
/// <param name="Name">Joint name matched against <see cref="BoneChannel.BoneName"/> when binding clips.</param>
/// <param name="Parent">Index of the parent bone in <see cref="SkeletonData.Bones"/>, or -1 for a root.</param>
/// <param name="BindPosition">Rest-pose translation relative to the parent bone.</param>
/// <param name="BindRotation">Rest-pose orientation relative to the parent bone.</param>
/// <param name="BindScale">Rest-pose scale relative to the parent bone.</param>
/// <param name="InverseBindMatrix">Transforms a vertex from mesh bind space into this bone's local space.</param>
/// <param name="BoundsCenter">Center of the bounding sphere in bone-local space of vertices weighted to this bone.</param>
/// <param name="BoundsRadius">Radius of that bone-local sphere, or negative when no vertex is weighted to this bone.</param>
[MemoryPackable]
public readonly partial record struct SkeletonBone(
    string Name,
    i32 Parent,
    Vector3 BindPosition,
    Quaternion BindRotation,
    Vector3 BindScale,
    Matrix4x4 InverseBindMatrix,
    Vector3 BoundsCenter,
    f32 BoundsRadius);

/// <summary>A skeleton's bone hierarchy in topological parent-before-child order.</summary>
/// <param name="RootToMesh">
/// Transforms root-bone space into mesh local space (<c>Invert(meshNodeGlobal)</c>, identity when the mesh node has no
/// transform). Applied to root bones after local TRS so animated root channels still land in mesh local space.
/// </param>
[MemoryPackable]
public sealed partial record SkeletonData(
    IReadOnlyList<SkeletonBone> Bones,
    Matrix4x4 RootToMesh = default)
{
    [MemoryPackIgnore]
    public Matrix4x4 EffectiveRootToMesh => RootToMesh == default ? Matrix4x4.Identity : RootToMesh;
}

/// <summary>
/// Per-vertex skin weights and skeleton stored alongside a skinned <see cref="AssetType.Mesh"/> under
/// <see cref="BlobVariant"/>. Each vertex has four bone indices and four weights summing to 1.
/// </summary>
[MemoryPackable]
public sealed partial record MeshSkinData(
    SkeletonData Skeleton,
    u16[] JointIndices,
    f32[] Weights)
{
    /// <summary>Blob variant id (ASCII "SKIN") distinguishing a skin blob from render vertex-layout blobs.</summary>
    public const u32 BlobVariant = 0x534B494Eu;

    /// <summary>Maximum bones influencing a single vertex.</summary>
    public const i32 InfluencesPerVertex = 4;

    [MemoryPackIgnore]
    public i32 VertexCount => JointIndices.Length / InfluencesPerVertex;
}

/// <summary>
/// Keyframe curves for one bone inside an <see cref="AnimationClipData"/>. Empty tracks leave the bone at its bind pose.
/// Times are in seconds, sorted ascending.
/// </summary>
[MemoryPackable]
public sealed partial record BoneChannel(
    string BoneName,
    f32[] PositionTimes,
    Vector3[] Positions,
    f32[] RotationTimes,
    Quaternion[] Rotations,
    f32[] ScaleTimes,
    Vector3[] Scales);

/// <summary>
/// A skeletal animation clip stored under <see cref="AssetType.SkeletalAnimation"/>. Channels bind to any skeleton by
/// <see cref="BoneChannel.BoneName"/>, so one clip can drive multiple meshes or character rigs with matching bone names.
/// </summary>
[MemoryPackable]
public sealed partial record AnimationClipData(
    string Name,
    f32 Duration,
    IReadOnlyList<BoneChannel> Channels);
