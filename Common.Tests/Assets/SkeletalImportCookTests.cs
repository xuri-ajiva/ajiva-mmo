using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using Common.Animation;
using Common.Assets;
using MemoryPack;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Common.Assets;
using Server.Common.Assets.Cooking;
using Xunit;

namespace Common.Tests.Assets;

public sealed class SkeletalImportCookTests
{
    private static readonly VertexLayout TestLayout = new(56,
    [
        new VertexElement("Position", VertexElementFormat.Float32x3, 0),
        new VertexElement("Tex0Coord", VertexElementFormat.Float32x2, 12),
        new VertexElement("Tex1Coord", VertexElementFormat.Float32x2, 20),
        new VertexElement("Normal", VertexElementFormat.Float32x3, 28),
        new VertexElement("Tangent", VertexElementFormat.Float32x4, 40),
    ]);

    [Fact]
    public void ImportAndCookRiggedGltf_ExtractsSkeletonWeightsAndClips()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ajiva-skel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var gltfPath = Path.Combine(dir, "articulated.gltf");
            File.WriteAllText(gltfPath, RiggedGltfBuilder.BuildArticulatedFigureGltf());

            var imported = ModelImporter.Import(gltfPath);
            Assert.Single(imported.Meshes);
            var mesh = imported.Meshes[0];
            Assert.NotNull(mesh.Skin);

            var skin = mesh.Skin!;
            Assert.Equal(mesh.Positions.Length, skin.VertexCount);
            Assert.True(skin.Skeleton.Bones.Count >= 5);

            // Topological order: every parent precedes its child.
            for (var i = 0; i < skin.Skeleton.Bones.Count; i++)
                Assert.True(skin.Skeleton.Bones[i].Parent < i);

            // Bind pose must yield identity skinning matrices for every deforming bone.
            var count = skin.Skeleton.Bones.Count;
            var local = new BonePose[count];
            var model = new Matrix4x4[count];
            var skinMats = new Matrix4x4[count];
            PoseEvaluator.SetBindPose(skin.Skeleton, local);
            PoseEvaluator.ComputeSkinningMatrices(skin.Skeleton, local, model, skinMats);
            foreach (var bone in skin.Skeleton.Bones)
            {
                if (bone.BoundsRadius < 0f) continue;
                var idx = skin.Skeleton.Bones.ToList().FindIndex(b => b.Name == bone.Name);
                var diff = Matrix4x4.Identity - skinMats[idx];
                Assert.True(MathF.Abs(diff.M11) < 1e-3f && MathF.Abs(diff.M41) < 1e-3f && MathF.Abs(diff.M42) < 1e-3f);
            }

            // Every vertex has normalized weights summing to 1.
            for (var v = 0; v < skin.VertexCount; v++)
            {
                var s = v * MeshSkinData.InfluencesPerVertex;
                var sum = skin.Weights[s] + skin.Weights[s + 1] + skin.Weights[s + 2] + skin.Weights[s + 3];
                Assert.InRange(sum, 0.999f, 1.001f);
            }

            // Animations: Idle and Wave imported cleanly.
            Assert.Equal(2, imported.AnimationClips.Count);
            Assert.Contains(imported.AnimationClips, c => c.Name == "Idle" && c.Duration > 1.5f);
            Assert.Contains(imported.AnimationClips, c => c.Name == "Wave" && c.Duration > 1.5f);

            // Cook through ModelSources and verify blobs and #animation resolution.
            var session = new CookSession(new MemoryBlobStore());
            var files = new SourceFiles(dir);
            var options = new ModelCookOptions("test", TestLayout);
            var sources = new ModelSources(session, files, null, options, NullLogger.Instance);

            var meshId = sources.Resolve(gltfPath, "mesh/Figure");
            var idleId = sources.Resolve(gltfPath, "animation/Idle");
            var waveId = sources.Resolve(gltfPath, "animation/Wave");

            var meshEntry = session.Entries.Single(e => e.Id == meshId);
            Assert.Equal(AssetType.Mesh, meshEntry.Type);
            var skinBlob = meshEntry.Blobs.Single(b => b.Variant == MeshSkinData.BlobVariant);
            using (var stream = session.Store.OpenRead(skinBlob.Hash)!)
            {
                var bytes = new u8[skinBlob.Size];
                stream.ReadExactly(bytes);
                var cookedSkin = MemoryPackSerializer.Deserialize<MeshSkinData>(bytes)!;
                Assert.Equal(skin.VertexCount, cookedSkin.VertexCount);
                Assert.Equal(skin.Skeleton.Bones.Count, cookedSkin.Skeleton.Bones.Count);
            }

            var waveEntry = session.Entries.Single(e => e.Id == waveId);
            Assert.Equal(AssetType.SkeletalAnimation, waveEntry.Type);
            using (var stream = session.Store.OpenRead(waveEntry.Blobs[0].Hash)!)
            {
                var bytes = new u8[waveEntry.Blobs[0].Size];
                stream.ReadExactly(bytes);
                var cookedClip = MemoryPackSerializer.Deserialize<AnimationClipData>(bytes)!;
                Assert.Equal("Wave", cookedClip.Name);
                Assert.True(cookedClip.Channels.Count >= 3);
            }

            Assert.NotEqual(idleId, waveId);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}

/// <summary>
/// Builds a self-contained glTF 2.0 rigged figure (5 bones: Root, Spine, Head, LeftArm, RightArm) with smooth
/// weight-painted transitions across joints and two animation clips (Idle, Wave).
/// </summary>
public static class RiggedGltfBuilder
{
    public static string BuildArticulatedFigureGltf()
    {
        List<Vector3> positions = [];
        List<Vector3> normals = [];
        List<Vector2> uvs = [];
        List<(u16 J0, u16 J1, u16 J2, u16 J3)> joints = [];
        List<Vector4> weights = [];
        List<u16> indices = [];

        // Bone layout (mesh bind space, Y up):
        // 0: Root     at (0, 0.0, 0)
        // 1: Spine    at (0, 0.9, 0)  (child of Root)
        // 2: Head     at (0, 1.8, 0)  (child of Spine)
        // 3: LeftArm  at (-0.42, 1.55, 0) (child of Spine)
        // 4: RightArm at ( 0.42, 1.55, 0) (child of Spine)

        // Torso + Head column: smooth cylinder from y = 0 to y = 2.35 with smooth weight gradients across Root -> Spine -> Head.
        const i32 rings = 24;
        const i32 segments = 16;
        AddTorso(positions, normals, uvs, joints, weights, indices, rings, segments);

        // Left & Right articulated arms extending outward along -X / +X with smooth shoulder weights (Spine <-> Arm).
        AddArm(positions, normals, uvs, joints, weights, indices, side: -1f, armBone: 3);
        AddArm(positions, normals, uvs, joints, weights, indices, side: 1f, armBone: 4);

        // Inverse bind matrices (translation-only bind pose -> simple negated global joint positions).
        Vector3[] jointWorld =
        [
            new(0f, 0f, 0f),
            new(0f, 0.9f, 0f),
            new(0f, 1.8f, 0f),
            new(-0.42f, 1.55f, 0f),
            new(0.42f, 1.55f, 0f),
        ];

        // Pack all binary sections into one buffer, 4-byte aligned.
        using var bin = new MemoryStream();
        List<object> bufferViews = [];
        List<object> accessors = [];

        i32 AddView(u8[] data, i32? target = null)
        {
            while (bin.Length % 4 != 0) bin.WriteByte(0);
            var offset = (i32)bin.Length;
            bin.Write(data);
            var view = target is { } t
                ? (object)new { buffer = 0, byteOffset = offset, byteLength = data.Length, target = t }
                : new { buffer = 0, byteOffset = offset, byteLength = data.Length };
            bufferViews.Add(view);
            return bufferViews.Count - 1;
        }

        i32 AddVec3Accessor(IReadOnlyList<Vector3> items, i32? target = 34962)
        {
            var data = new u8[items.Count * 12];
            var min = new Vector3(f32.PositiveInfinity);
            var max = new Vector3(f32.NegativeInfinity);
            for (var i = 0; i < items.Count; i++)
            {
                var v = items[i];
                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 12), v.X);
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 12 + 4), v.Y);
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 12 + 8), v.Z);
            }

            var bv = AddView(data, target);
            accessors.Add(new
            {
                bufferView = bv,
                componentType = 5126,
                count = items.Count,
                type = "VEC3",
                min = new[] { min.X, min.Y, min.Z },
                max = new[] { max.X, max.Y, max.Z },
            });
            return accessors.Count - 1;
        }

        i32 AddVec2Accessor(IReadOnlyList<Vector2> items)
        {
            var data = new u8[items.Count * 8];
            for (var i = 0; i < items.Count; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 8), items[i].X);
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 8 + 4), items[i].Y);
            }

            var bv = AddView(data, 34962);
            accessors.Add(new { bufferView = bv, componentType = 5126, count = items.Count, type = "VEC2" });
            return accessors.Count - 1;
        }

        i32 AddJointsAccessor(IReadOnlyList<(u16 J0, u16 J1, u16 J2, u16 J3)> items)
        {
            var data = new u8[items.Count * 8];
            for (var i = 0; i < items.Count; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 8), items[i].J0);
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 8 + 2), items[i].J1);
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 8 + 4), items[i].J2);
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 8 + 6), items[i].J3);
            }

            var bv = AddView(data, 34962);
            accessors.Add(new { bufferView = bv, componentType = 5123, count = items.Count, type = "VEC4" });
            return accessors.Count - 1;
        }

        i32 AddVec4Accessor(IReadOnlyList<Vector4> items, i32? target = 34962)
        {
            var data = new u8[items.Count * 16];
            for (var i = 0; i < items.Count; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 16), items[i].X);
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 16 + 4), items[i].Y);
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 16 + 8), items[i].Z);
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 16 + 12), items[i].W);
            }

            var bv = AddView(data, target);
            accessors.Add(new { bufferView = bv, componentType = 5126, count = items.Count, type = "VEC4" });
            return accessors.Count - 1;
        }

        i32 AddIndicesAccessor(IReadOnlyList<u16> items)
        {
            var data = new u8[items.Count * 2];
            for (var i = 0; i < items.Count; i++)
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 2), items[i]);
            var bv = AddView(data, 34963);
            accessors.Add(new { bufferView = bv, componentType = 5123, count = items.Count, type = "SCALAR" });
            return accessors.Count - 1;
        }

        i32 AddMat4Accessor(IReadOnlyList<Matrix4x4> items)
        {
            // glTF stores matrices column-major; System.Numerics Matrix4x4 row-vector M41..M43 is translation,
            // which sits in column 3 (elements 12..14) of a column-major matrix — same flat order!
            var data = new u8[items.Count * 64];
            for (var i = 0; i < items.Count; i++)
            {
                var m = items[i];
                f32[] flat =
                [
                    m.M11, m.M12, m.M13, m.M14,
                    m.M21, m.M22, m.M23, m.M24,
                    m.M31, m.M32, m.M33, m.M34,
                    m.M41, m.M42, m.M43, m.M44,
                ];
                for (var k = 0; k < 16; k++)
                    BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 64 + k * 4), flat[k]);
            }

            var bv = AddView(data);
            accessors.Add(new { bufferView = bv, componentType = 5126, count = items.Count, type = "MAT4" });
            return accessors.Count - 1;
        }

        i32 AddScalarAccessor(IReadOnlyList<f32> items)
        {
            var data = new u8[items.Count * 4];
            var min = f32.PositiveInfinity;
            var max = f32.NegativeInfinity;
            for (var i = 0; i < items.Count; i++)
            {
                min = MathF.Min(min, items[i]);
                max = MathF.Max(max, items[i]);
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 4), items[i]);
            }

            var bv = AddView(data);
            accessors.Add(new
            {
                bufferView = bv,
                componentType = 5126,
                count = items.Count,
                type = "SCALAR",
                min = new[] { min },
                max = new[] { max },
            });
            return accessors.Count - 1;
        }

        i32 AddQuatAccessor(IReadOnlyList<Quaternion> items) =>
            AddVec4Accessor([.. items.Select(q => new Vector4(q.X, q.Y, q.Z, q.W))], target: null);

        var posAcc = AddVec3Accessor(positions);
        var normAcc = AddVec3Accessor(normals);
        var uvAcc = AddVec2Accessor(uvs);
        var jointAcc = AddJointsAccessor(joints);
        var weightAcc = AddVec4Accessor(weights);
        var idxAcc = AddIndicesAccessor(indices);

        var invBindAcc = AddMat4Accessor([.. jointWorld.Select(p => Matrix4x4.CreateTranslation(-p))]);

        // Animation 0: Idle (2.0s gentle sway + arm breathing)
        f32[] times = [0f, 0.5f, 1.0f, 1.5f, 2.0f];
        var timeAcc = AddScalarAccessor(times);

        var idleSpine = AddQuatAccessor([
            Quaternion.Identity,
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.14f),
            Quaternion.Identity,
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.14f),
            Quaternion.Identity,
        ]);
        var idleLeftArm = AddQuatAccessor([
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.35f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.55f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.35f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.2f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.35f),
        ]);
        var idleRightArm = AddQuatAccessor([
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.35f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.2f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.35f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.55f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.35f),
        ]);

        // Animation 1: Wave (2.0s dramatic torso bend + high waving right arm + head tilt)
        var waveSpine = AddQuatAccessor([
            Quaternion.Identity,
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.55f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.35f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.45f),
            Quaternion.Identity,
        ]);
        var waveHead = AddQuatAccessor([
            Quaternion.Identity,
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.35f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.45f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.30f),
            Quaternion.Identity,
        ]);
        var waveRightArm = AddQuatAccessor([
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.3f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 1.15f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.55f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 1.25f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.3f),
        ]);
        var waveLeftArm = AddQuatAccessor([
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.3f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.9f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.4f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.8f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.3f),
        ]);

        var base64 = Convert.ToBase64String(bin.ToArray());

        // Nodes:
        // 0: FigureMesh (mesh 0, skin 0)
        // 1: Root     -> child 2
        // 2: Spine    -> children 3, 4, 5
        // 3: Head
        // 4: LeftArm
        // 5: RightArm
        var gltf = new
        {
            asset = new { version = "2.0", generator = "Ajiva RiggedGltfBuilder" },
            scene = 0,
            scenes = new[] { new { nodes = new[] { 0, 1 } } },
            nodes = new object[]
            {
                new { name = "FigureMesh", mesh = 0, skin = 0 },
                new { name = "Root", translation = new[] { 0f, 0f, 0f }, children = new[] { 2 } },
                new { name = "Spine", translation = new[] { 0f, 0.9f, 0f }, children = new[] { 3, 4, 5 } },
                new { name = "Head", translation = new[] { 0f, 0.9f, 0f } },
                new { name = "LeftArm", translation = new[] { -0.42f, 0.65f, 0f } },
                new { name = "RightArm", translation = new[] { 0.42f, 0.65f, 0f } },
            },
            materials = new[]
            {
                new
                {
                    name = "CeramicGold",
                    pbrMetallicRoughness = new
                    {
                        baseColorFactor = new[] { 0.85f, 0.68f, 0.38f, 1.0f },
                        metallicFactor = 0.25f,
                        roughnessFactor = 0.38f,
                    },
                },
            },
            meshes = new[]
            {
                new
                {
                    name = "Figure",
                    primitives = new[]
                    {
                        new
                        {
                            attributes = new Dictionary<string, i32>
                            {
                                ["POSITION"] = posAcc,
                                ["NORMAL"] = normAcc,
                                ["TEXCOORD_0"] = uvAcc,
                                ["JOINTS_0"] = jointAcc,
                                ["WEIGHTS_0"] = weightAcc,
                            },
                            indices = idxAcc,
                            material = 0,
                        },
                    },
                },
            },
            skins = new[]
            {
                new
                {
                    name = "FigureRig",
                    inverseBindMatrices = invBindAcc,
                    skeleton = 1,
                    joints = new[] { 1, 2, 3, 4, 5 },
                },
            },
            animations = new object[]
            {
                new
                {
                    name = "Idle",
                    samplers = new[]
                    {
                        new { input = timeAcc, output = idleSpine, interpolation = "LINEAR" },
                        new { input = timeAcc, output = idleLeftArm, interpolation = "LINEAR" },
                        new { input = timeAcc, output = idleRightArm, interpolation = "LINEAR" },
                    },
                    channels = new[]
                    {
                        new { sampler = 0, target = new { node = 2, path = "rotation" } },
                        new { sampler = 1, target = new { node = 4, path = "rotation" } },
                        new { sampler = 2, target = new { node = 5, path = "rotation" } },
                    },
                },
                new
                {
                    name = "Wave",
                    samplers = new[]
                    {
                        new { input = timeAcc, output = waveSpine, interpolation = "LINEAR" },
                        new { input = timeAcc, output = waveHead, interpolation = "LINEAR" },
                        new { input = timeAcc, output = waveRightArm, interpolation = "LINEAR" },
                        new { input = timeAcc, output = waveLeftArm, interpolation = "LINEAR" },
                    },
                    channels = new[]
                    {
                        new { sampler = 0, target = new { node = 2, path = "rotation" } },
                        new { sampler = 1, target = new { node = 3, path = "rotation" } },
                        new { sampler = 2, target = new { node = 5, path = "rotation" } },
                        new { sampler = 3, target = new { node = 4, path = "rotation" } },
                    },
                },
            },
            buffers = new[]
            {
                new { uri = $"data:application/octet-stream;base64,{base64}", byteLength = (i32)bin.Length },
            },
            bufferViews,
            accessors,
        };

        return JsonSerializer.Serialize(gltf, new JsonSerializerOptions { WriteIndented = false });
    }

    private static void AddTorso(
        List<Vector3> positions,
        List<Vector3> normals,
        List<Vector2> uvs,
        List<(u16, u16, u16, u16)> joints,
        List<Vector4> weights,
        List<u16> indices,
        i32 rings,
        i32 segments)
    {
        var baseVertex = (u16)positions.Count;
        for (var r = 0; r <= rings; r++)
        {
            var t = (f32)r / rings;
            var y = t * 2.35f;
            // Profile: base pedestal -> narrow waist -> broad shoulders -> neck -> rounded head.
            var radius = y switch
            {
                < 0.15f => 0.36f,
                < 0.9f => Lerp(0.32f, 0.24f, (y - 0.15f) / 0.75f),
                < 1.65f => Lerp(0.24f, 0.38f, (y - 0.9f) / 0.75f),
                < 1.85f => Lerp(0.38f, 0.16f, (y - 1.65f) / 0.20f),
                < 2.25f => 0.28f * MathF.Sin(Math.Clamp((y - 1.82f) / 0.45f, 0.05f, 0.95f) * MathF.PI),
                _ => 0.04f,
            };

            // Smooth weight paint across Root (0) -> Spine (1) -> Head (2).
            var wSpine = SmoothStep(0.55f, 1.25f, y);
            var wHead = SmoothStep(1.65f, 1.95f, y);
            var wRoot = 1f - wSpine;
            var wMid = wSpine * (1f - wHead);
            var wTop = wSpine * wHead;
            var sum = wRoot + wMid + wTop;
            var w = new Vector4(wRoot / sum, wMid / sum, wTop / sum, 0f);

            for (var s = 0; s <= segments; s++)
            {
                var u = (f32)s / segments;
                var angle = u * MathF.Tau;
                var nx = MathF.Cos(angle);
                var nz = MathF.Sin(angle);
                positions.Add(new Vector3(nx * radius, y, nz * radius));
                normals.Add(Vector3.Normalize(new Vector3(nx, 0f, nz)));
                uvs.Add(new Vector2(u, t));
                joints.Add((0, 1, 2, 0));
                weights.Add(w);
            }
        }

        var stride = segments + 1;
        for (var r = 0; r < rings; r++)
        {
            for (var s = 0; s < segments; s++)
            {
                var a = (u16)(baseVertex + r * stride + s);
                var b = (u16)(a + 1);
                var c = (u16)(a + stride);
                var d = (u16)(c + 1);
                indices.Add(a);
                indices.Add(c);
                indices.Add(b);
                indices.Add(b);
                indices.Add(c);
                indices.Add(d);
            }
        }
    }

    private static void AddArm(
        List<Vector3> positions,
        List<Vector3> normals,
        List<Vector2> uvs,
        List<(u16, u16, u16, u16)> joints,
        List<Vector4> weights,
        List<u16> indices,
        f32 side,
        u16 armBone)
    {
        const i32 rings = 10;
        const i32 segments = 10;
        var baseVertex = (u16)positions.Count;
        var shoulderY = 1.55f;
        var startX = side * 0.30f;
        var length = 0.95f;

        for (var r = 0; r <= rings; r++)
        {
            var t = (f32)r / rings;
            var x = startX + side * (t * length);
            var radius = t > 0.92f ? 0.03f : Lerp(0.13f, 0.09f, t);
            // Smooth shoulder blend from Spine (1) to armBone (3 or 4).
            var wArm = SmoothStep(0.05f, 0.35f, t);
            var w = new Vector4(1f - wArm, wArm, 0f, 0f);

            for (var s = 0; s <= segments; s++)
            {
                var u = (f32)s / segments;
                var angle = u * MathF.Tau;
                var ny = MathF.Cos(angle);
                var nz = MathF.Sin(angle);
                positions.Add(new Vector3(x, shoulderY + ny * radius, nz * radius));
                normals.Add(Vector3.Normalize(new Vector3(0f, ny, nz)));
                uvs.Add(new Vector2(u, t));
                joints.Add((1, armBone, 0, 0));
                weights.Add(w);
            }
        }

        var stride = segments + 1;
        for (var r = 0; r < rings; r++)
        {
            for (var s = 0; s < segments; s++)
            {
                var a = (u16)(baseVertex + r * stride + s);
                var b = (u16)(a + 1);
                var c = (u16)(a + stride);
                var d = (u16)(c + 1);
                if (side > 0f)
                {
                    indices.Add(a);
                    indices.Add(b);
                    indices.Add(c);
                    indices.Add(b);
                    indices.Add(d);
                    indices.Add(c);
                }
                else
                {
                    indices.Add(a);
                    indices.Add(c);
                    indices.Add(b);
                    indices.Add(b);
                    indices.Add(c);
                    indices.Add(d);
                }
            }
        }
    }

    private static f32 Lerp(f32 a, f32 b, f32 t) => a + (b - a) * Math.Clamp(t, 0f, 1f);

    private static f32 SmoothStep(f32 edge0, f32 edge1, f32 x)
    {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
