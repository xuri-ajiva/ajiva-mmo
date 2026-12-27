using System.Numerics;
using Engine.Common.Core.Animation;
using Engine.Common.Core.Assets;
using Xunit;

namespace Tests.Common.Animation;

public sealed class PoseEvaluatorTests
{
    private static SkeletonData TwoBoneSkeleton(Matrix4x4? rootToMesh = null)
    {
        var rootBind = Matrix4x4.CreateTranslation(0, 0, 0);
        var upperLocal = Matrix4x4.CreateTranslation(0, 1, 0);
        var upperBind = upperLocal * rootBind;
        var rootTo = rootToMesh ?? Matrix4x4.Identity;
        var rootModel = rootBind * rootTo;
        var upperModel = upperBind * rootTo;
        Matrix4x4.Invert(rootModel, out var invRoot);
        Matrix4x4.Invert(upperModel, out var invUpper);

        return new SkeletonData(
        [
            new SkeletonBone("Root", -1, Vector3.Zero, Quaternion.Identity, Vector3.One, invRoot, new Vector3(0, 0.5f, 0), 0.6f),
            new SkeletonBone("Upper", 0, new Vector3(0, 1, 0), Quaternion.Identity, Vector3.One, invUpper, new Vector3(0, 0.5f, 0), 0.6f),
        ], rootTo);
    }

    [Fact]
    public void BindPose_ProducesIdentitySkinMatrices_EvenWithNonIdentityRootToMesh()
    {
        var rootToMesh = Matrix4x4.CreateRotationY(0.7f) * Matrix4x4.CreateTranslation(2, -1, 3);
        var skeleton = TwoBoneSkeleton(rootToMesh);
        Span<BonePose> local = stackalloc BonePose[2];
        Span<Matrix4x4> model = stackalloc Matrix4x4[2];
        Span<Matrix4x4> skin = stackalloc Matrix4x4[2];

        PoseEvaluator.SetBindPose(skeleton, local);
        PoseEvaluator.ComputeSkinningMatrices(skeleton, local, model, skin);

        for (var i = 0; i < 2; i++)
            AssertMatrixNear(Matrix4x4.Identity, skin[i]);
    }

    [Fact]
    public void ChildBoneRotation_RotatesVertexAroundJointPivot()
    {
        var skeleton = TwoBoneSkeleton();
        Span<BonePose> local = stackalloc BonePose[2];
        Span<Matrix4x4> model = stackalloc Matrix4x4[2];
        Span<Matrix4x4> skin = stackalloc Matrix4x4[2];

        PoseEvaluator.SetBindPose(skeleton, local);
        // Rotate Upper 90 degrees around +Z at joint pivot (0, 1, 0).
        local[1] = local[1] with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f) };
        PoseEvaluator.ComputeSkinningMatrices(skeleton, local, model, skin);

        // Tip at (0, 2, 0) is 1 unit above pivot (0, 1, 0); +90 deg around +Z maps +Y to -X => (-1, 1, 0).
        var tip = Vector3.Transform(new Vector3(0, 2, 0), skin[1]);
        AssertVectorNear(new Vector3(-1, 1, 0), tip);
    }

    [Fact]
    public void SampleClip_HandlesShortestPathSlerpLoopingAndClamping()
    {
        var skeleton = TwoBoneSkeleton();
        var q0 = Quaternion.Identity;
        // Negated quaternion represents the same 90-deg rotation; slerp must flip hemisphere and take the 45-deg midpoint.
        var q1 = -Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        var clip = new AnimationClipData("Bend", 2f,
        [
            new BoneChannel("Upper",
                [], [],
                [0f, 2f], [q0, q1],
                [], []),
        ]);
        var binding = CompiledClipBinding.Bind(skeleton, clip);
        Span<BonePose> local = stackalloc BonePose[2];

        // Midpoint at t = 1s => 45 degrees around +Z.
        PoseEvaluator.SampleClip(skeleton, clip, binding, 1f, loop: true, local);
        var expectedMid = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4f);
        Assert.True(MathF.Abs(Quaternion.Dot(expectedMid, local[1].Rotation)) > 0.9999f);

        // Looping wrap: t = 3s wraps to t = 1s.
        PoseEvaluator.SampleClip(skeleton, clip, binding, 3f, loop: true, local);
        Assert.True(MathF.Abs(Quaternion.Dot(expectedMid, local[1].Rotation)) > 0.9999f);

        // Non-looping clamp: t = 5s clamps to t = 2s (90 deg).
        PoseEvaluator.SampleClip(skeleton, clip, binding, 5f, loop: false, local);
        var expectedEnd = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        Assert.True(MathF.Abs(Quaternion.Dot(expectedEnd, local[1].Rotation)) > 0.9999f);
    }

    [Fact]
    public void BlendPoses_ProducesMidpointRotationWithoutShrinkage()
    {
        var skeleton = TwoBoneSkeleton();
        Span<BonePose> poseA = stackalloc BonePose[2];
        Span<BonePose> poseB = stackalloc BonePose[2];
        Span<BonePose> blended = stackalloc BonePose[2];
        Span<Matrix4x4> model = stackalloc Matrix4x4[2];
        Span<Matrix4x4> skin = stackalloc Matrix4x4[2];

        PoseEvaluator.SetBindPose(skeleton, poseA);
        PoseEvaluator.SetBindPose(skeleton, poseB);
        poseB[1] = poseB[1] with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f) };

        PoseEvaluator.BlendPoses(poseA, poseB, 0.5f, blended);
        PoseEvaluator.ComputeSkinningMatrices(skeleton, blended, model, skin);

        var tip = Vector3.Transform(new Vector3(0, 2, 0), skin[1]);
        var s = MathF.Sqrt(0.5f);
        AssertVectorNear(new Vector3(-s, 1f + s, 0), tip);
    }

    [Fact]
    public void CompiledClipBinding_MatchesBonesByNameRegardlessOfOrder()
    {
        var skeleton = TwoBoneSkeleton();
        var clip = new AnimationClipData("Reordered", 1f,
        [
            new BoneChannel("UnusedBone", [0f], [new Vector3(99, 0, 0)], [], [], [], []),
            new BoneChannel("Upper", [0f], [new Vector3(0, 2, 0)], [], [], [], []),
        ]);

        var binding = CompiledClipBinding.Bind(skeleton, clip);
        Assert.Equal(1, binding.Pairs.Length);
        Assert.Equal((1, 1), binding.Pairs[0]);

        Span<BonePose> local = stackalloc BonePose[2];
        PoseEvaluator.SampleClip(skeleton, clip, binding, 0f, loop: true, local);
        AssertVectorNear(new Vector3(0, 2, 0), local[1].Position);
        AssertVectorNear(Vector3.Zero, local[0].Position);
    }

    [Fact]
    public void ComputePoseBounds_TracksDeformedLimb()
    {
        var skeleton = TwoBoneSkeleton();
        Span<BonePose> local = stackalloc BonePose[2];
        Span<Matrix4x4> model = stackalloc Matrix4x4[2];
        Span<Matrix4x4> skin = stackalloc Matrix4x4[2];

        PoseEvaluator.SetBindPose(skeleton, local);
        local[0] = local[0] with { Position = new Vector3(10, 0, 0) };
        PoseEvaluator.ComputeSkinningMatrices(skeleton, local, model, skin);

        var (center, radius) = PoseEvaluator.ComputePoseBounds(skeleton, model, (Vector3.Zero, 1f));
        var tip = Vector3.Transform(new Vector3(0, 2, 0), skin[1]);
        Assert.True(Vector3.Distance(center, tip) <= radius + 1e-3f);
    }

    private static void AssertVectorNear(Vector3 expected, Vector3 actual, f32 eps = 1e-4f)
    {
        Assert.True(Vector3.Distance(expected, actual) <= eps, $"Expected {expected}, got {actual}");
    }

    private static void AssertMatrixNear(Matrix4x4 expected, Matrix4x4 actual, f32 eps = 1e-4f)
    {
        var d = expected - actual;
        f32 max = MathF.Max(
            MathF.Max(MathF.Max(MathF.Abs(d.M11), MathF.Abs(d.M12)), MathF.Max(MathF.Abs(d.M13), MathF.Abs(d.M14))),
            MathF.Max(
                MathF.Max(MathF.Max(MathF.Abs(d.M21), MathF.Abs(d.M22)), MathF.Max(MathF.Abs(d.M23), MathF.Abs(d.M24))),
                MathF.Max(
                    MathF.Max(MathF.Max(MathF.Abs(d.M31), MathF.Abs(d.M32)), MathF.Max(MathF.Abs(d.M33), MathF.Abs(d.M34))),
                    MathF.Max(MathF.Max(MathF.Abs(d.M41), MathF.Abs(d.M42)), MathF.Max(MathF.Abs(d.M43), MathF.Abs(d.M44))))));
        Assert.True(max <= eps, $"Matrix diff {max} exceeds {eps}");
    }
}
