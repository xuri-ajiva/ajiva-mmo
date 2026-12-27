using System.Numerics;
using Engine.Common.Core.Assets;

namespace Engine.Common.Core.Animation;

/// <summary>Local TRS transform of one bone relative to its parent.</summary>
public readonly record struct BonePose(Vector3 Position, Quaternion Rotation, Vector3 Scale)
{
    public static BonePose Identity => new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    public Matrix4x4 ToMatrix() =>
        Matrix4x4.CreateScale(Scale) *
        Matrix4x4.CreateFromQuaternion(Rotation) *
        Matrix4x4.CreateTranslation(Position);
}

/// <summary>
/// Pre-resolved mapping from an <see cref="AnimationClipData"/>'s channels to bone indices of a specific
/// <see cref="SkeletonData"/>, avoiding string dictionary lookups during per-frame pose evaluation.
/// </summary>
public sealed class CompiledClipBinding
{
    /// <summary>Pairs of (channel index in clip, bone index in skeleton) for every matched bone.</summary>
    public ReadOnlySpan<(i32 ChannelIndex, i32 BoneIndex)> Pairs => _pairs;

    private readonly (i32 ChannelIndex, i32 BoneIndex)[] _pairs;

    private CompiledClipBinding((i32 ChannelIndex, i32 BoneIndex)[] pairs) => _pairs = pairs;

    public static CompiledClipBinding Bind(SkeletonData skeleton, AnimationClipData clip)
    {
        Dictionary<string, i32> boneByName = new(skeleton.Bones.Count, StringComparer.Ordinal);
        for (var i = 0; i < skeleton.Bones.Count; i++)
            boneByName.TryAdd(skeleton.Bones[i].Name, i);

        List<(i32, i32)> matched = new(Math.Min(clip.Channels.Count, skeleton.Bones.Count));
        for (var c = 0; c < clip.Channels.Count; c++)
        {
            if (boneByName.TryGetValue(clip.Channels[c].BoneName, out var bone))
                matched.Add((c, bone));
        }

        return new CompiledClipBinding([.. matched]);
    }
}

/// <summary>
/// Pure deterministic skeletal animation math: keyframe sampling, local-TRS pose blending, forward kinematics,
/// inverse-bind skinning matrices, and per-pose coarse bounding spheres.
/// </summary>
public static class PoseEvaluator
{
    /// <summary>Writes the skeleton's rest-pose local TRS into <paramref name="localPoses"/>.</summary>
    public static void SetBindPose(SkeletonData skeleton, Span<BonePose> localPoses)
    {
        var bones = skeleton.Bones;
        for (var i = 0; i < bones.Count; i++)
        {
            var bone = bones[i];
            localPoses[i] = new BonePose(bone.BindPosition, bone.BindRotation, bone.BindScale);
        }
    }

    /// <summary>
    /// Samples <paramref name="clip"/> at <paramref name="time"/> seconds into <paramref name="localPoses"/>.
    /// Unanimated bones and empty tracks keep their skeleton bind pose.
    /// </summary>
    public static void SampleClip(
        SkeletonData skeleton,
        AnimationClipData clip,
        CompiledClipBinding binding,
        f32 time,
        bool loop,
        Span<BonePose> localPoses)
    {
        SetBindPose(skeleton, localPoses);
        var sampleTime = WrapTime(time, clip.Duration, loop);
        var channels = clip.Channels;
        foreach (var (channelIndex, boneIndex) in binding.Pairs)
        {
            var channel = channels[channelIndex];
            var pose = localPoses[boneIndex];
            var position = channel.Positions.Length > 0
                ? SampleVec3(channel.PositionTimes, channel.Positions, sampleTime)
                : pose.Position;
            var rotation = channel.Rotations.Length > 0
                ? SampleQuat(channel.RotationTimes, channel.Rotations, sampleTime)
                : pose.Rotation;
            var scale = channel.Scales.Length > 0
                ? SampleVec3(channel.ScaleTimes, channel.Scales, sampleTime)
                : pose.Scale;
            localPoses[boneIndex] = new BonePose(position, rotation, scale);
        }
    }

    /// <summary>
    /// Blends two local-space bone poses before forward kinematics using linear interpolation for translation/scale
    /// and shortest-path slerp for rotation.
    /// </summary>
    public static void BlendPoses(
        ReadOnlySpan<BonePose> from,
        ReadOnlySpan<BonePose> to,
        f32 weight,
        Span<BonePose> output)
    {
        var t = Math.Clamp(weight, 0f, 1f);
        var count = from.Length;
        for (var i = 0; i < count; i++)
        {
            var a = from[i];
            var b = to[i];
            var rotB = Quaternion.Dot(a.Rotation, b.Rotation) < 0f ? -b.Rotation : b.Rotation;
            output[i] = new BonePose(
                Vector3.Lerp(a.Position, b.Position, t),
                Quaternion.Normalize(Quaternion.Slerp(a.Rotation, rotB, t)),
                Vector3.Lerp(a.Scale, b.Scale, t));
        }
    }

    /// <summary>
    /// Runs forward kinematics over <paramref name="localPoses"/> to fill <paramref name="modelMatrices"/> (bone space
    /// to mesh space) and <paramref name="skinMatrices"/> (bind-pose mesh space to posed mesh space).
    /// </summary>
    public static void ComputeSkinningMatrices(
        SkeletonData skeleton,
        ReadOnlySpan<BonePose> localPoses,
        Span<Matrix4x4> modelMatrices,
        Span<Matrix4x4> skinMatrices)
    {
        var bones = skeleton.Bones;
        var rootToMesh = skeleton.EffectiveRootToMesh;
        for (var i = 0; i < bones.Count; i++)
        {
            var local = localPoses[i].ToMatrix();
            var parent = bones[i].Parent;
            var model = parent >= 0 ? local * modelMatrices[parent] : local * rootToMesh;
            modelMatrices[i] = model;
            skinMatrices[i] = bones[i].InverseBindMatrix * model;
        }
    }

    /// <summary>
    /// Computes an object-space bounding sphere enclosing every bone's transformed local bounds, for coarse culling.
    /// Returns <paramref name="fallback"/> when no bone carries vertex bounds.
    /// </summary>
    public static (Vector3 Center, f32 Radius) ComputePoseBounds(
        SkeletonData skeleton,
        ReadOnlySpan<Matrix4x4> modelMatrices,
        (Vector3 Center, f32 Radius) fallback)
    {
        var min = new Vector3(f32.PositiveInfinity);
        var max = new Vector3(f32.NegativeInfinity);
        var any = false;
        var bones = skeleton.Bones;
        for (var i = 0; i < bones.Count; i++)
        {
            var bone = bones[i];
            if (bone.BoundsRadius < 0f) continue;

            var m = modelMatrices[i];
            var center = Vector3.Transform(bone.BoundsCenter, m);
            var sx = new Vector3(m.M11, m.M12, m.M13).Length();
            var sy = new Vector3(m.M21, m.M22, m.M23).Length();
            var sz = new Vector3(m.M31, m.M32, m.M33).Length();
            var radius = bone.BoundsRadius * MathF.Max(sx, MathF.Max(sy, sz));
            var extent = new Vector3(radius);
            min = Vector3.Min(min, center - extent);
            max = Vector3.Max(max, center + extent);
            any = true;
        }

        if (!any) return fallback;
        var boxCenter = (min + max) * 0.5f;
        var boxRadius = Vector3.Distance(boxCenter, max);
        return (boxCenter, boxRadius);
    }

    /// <summary>Normalizes playback time into [0, duration], wrapping when looping and clamping otherwise.</summary>
    public static f32 WrapTime(f32 time, f32 duration, bool loop)
    {
        if (duration <= 0f) return 0f;
        if (!loop) return Math.Clamp(time, 0f, duration);
        var wrapped = time - MathF.Floor(time / duration) * duration;
        return wrapped < 0f ? wrapped + duration : wrapped;
    }

    private static Vector3 SampleVec3(f32[] times, Vector3[] values, f32 time)
    {
        if (values.Length == 1 || time <= times[0]) return values[0];
        var last = values.Length - 1;
        if (time >= times[last]) return values[last];

        var next = FindUpperBound(times, time);
        var prev = next - 1;
        var span = times[next] - times[prev];
        var t = span > 0f ? (time - times[prev]) / span : 0f;
        return Vector3.Lerp(values[prev], values[next], t);
    }

    private static Quaternion SampleQuat(f32[] times, Quaternion[] values, f32 time)
    {
        if (values.Length == 1 || time <= times[0]) return values[0];
        var last = values.Length - 1;
        if (time >= times[last]) return values[last];

        var next = FindUpperBound(times, time);
        var prev = next - 1;
        var span = times[next] - times[prev];
        var t = span > 0f ? (time - times[prev]) / span : 0f;
        var a = values[prev];
        var b = values[next];
        if (Quaternion.Dot(a, b) < 0f) b = -b;
        return Quaternion.Normalize(Quaternion.Slerp(a, b, t));
    }

    /// <summary>First index i in [1, times.Length - 1] with times[i] > time.</summary>
    private static i32 FindUpperBound(f32[] times, f32 time)
    {
        var lo = 1;
        var hi = times.Length - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (times[mid] <= time) lo = mid + 1;
            else hi = mid;
        }

        return lo;
    }
}
