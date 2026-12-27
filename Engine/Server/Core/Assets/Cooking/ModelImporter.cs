using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Engine.Common.Core.Assets;
using Engine.Server.Core.Assets.Cooking.Shapes;
using Silk.NET.Assimp;
using AssimpScene = Silk.NET.Assimp.Scene;
using SkeletonBone = Engine.Common.Core.Assets.SkeletonBone;

namespace Engine.Server.Core.Assets.Cooking;

/// <param name="BaseColorTexture">Path as written in the model file; resolve it with a <see cref="SourceFiles"/>.</param>
/// <param name="Transparent">Whether the file wants the material blended: its opacity is below 1, or glTF says so.</param>
/// <param name="Metallic">Null if the file doesn't say.</param>
/// <param name="Roughness">Null if the file doesn't say.</param>
/// <param name="MetallicRoughnessTexture">Multiplies the two above: roughness in green, metalness in blue.</param>
/// <param name="MaterialFile">A <c>*.material.json</c> that is used instead of all the others, relative to the model.</param>
public sealed record ImportedMaterial(string Name, Vector4 BaseColor, string? BaseColorTexture, string? NormalTexture,
    bool Transparent = false, f32? Metallic = null, f32? Roughness = null, string? MetallicRoughnessTexture = null,
    string? MaterialFile = null);

/// <param name="Transform">Model to world, row vectors, with the import scale applied.</param>
public readonly record struct ImportedInstance(i32 Mesh, Matrix4x4 Transform);

public sealed record ImportedModel(
    IReadOnlyList<MeshSource> Meshes,
    IReadOnlyList<i32> MeshMaterials,
    IReadOnlyList<ImportedMaterial> Materials,
    IReadOnlyList<ImportedInstance> Instances,
    IReadOnlyList<AnimationClipData>? Animations = null)
{
    public IReadOnlyList<AnimationClipData> AnimationClips => Animations ?? [];
}

/// <summary>Imports a model file (FBX, OBJ, glTF, ...) through Assimp into triangle meshes, materials, rigs, clips and instances.</summary>
public static unsafe class ModelImporter
{
    private const PostProcessSteps Steps = PostProcessSteps.Triangulate | PostProcessSteps.CalculateTangentSpace
        | PostProcessSteps.JoinIdenticalVertices | PostProcessSteps.GenerateSmoothNormals
        | PostProcessSteps.SortByPrimitiveType | PostProcessSteps.ImproveCacheLocality
        | PostProcessSteps.LimitBoneWeights;

    // Assimp texture types used in $tex.file property semantics.
    private const u32 TextureTypeDiffuse = 1;
    private const u32 TextureTypeNormals = 6;
    private const u32 TextureTypeGltfMetallicRoughness = 27;

    /// <param name="scale">Applied to every instance, for example 0.01 for a model authored in centimetres.</param>
    public static ImportedModel Import(string path, f32 scale = 1f)
    {
        if (!System.IO.File.Exists(path)) throw new FileNotFoundException("Model not found.", path);
        if (ShapeModels.IsShape(path)) return ShapeModels.Read(path, scale);

        var assimp = Assimp.GetApi();
        var scene = assimp.ImportFile(path, (u32)Steps);
        if (scene == null || scene->MRootNode == null)
            throw new InvalidDataException($"Assimp could not import {path}: {assimp.GetErrorStringS()}");
        try
        {
            List<MeshSource> meshes = [];
            List<i32> meshMaterials = [];
            // Assimp mesh index to ours; points and lines are dropped.
            var meshIndex = new i32[scene->MNumMeshes];
            var meshGlobals = CollectMeshNodeGlobals(scene->MRootNode, Matrix4x4.Identity, (i32)scene->MNumMeshes);
            for (var i = 0; i < scene->MNumMeshes; i++)
            {
                var mesh = scene->MMeshes[i];
                // After SortByPrimitiveType a mesh holds one kind; Triangulate may add the n-gon encoding flag.
                const u32 pointsOrLines = (u32)(PrimitiveType.Point | PrimitiveType.Line);
                if ((mesh->MPrimitiveTypes & pointsOrLines) != 0
                    || (mesh->MPrimitiveTypes & (u32)PrimitiveType.Triangle) == 0 || mesh->MNumFaces == 0)
                {
                    meshIndex[i] = -1;
                    continue;
                }

                meshIndex[i] = meshes.Count;
                meshes.Add(ReadMesh(mesh, scene->MRootNode, meshGlobals[i]));
                meshMaterials.Add((i32)mesh->MMaterialIndex);
            }

            List<ImportedMaterial> materials = [];
            for (var i = 0; i < scene->MNumMaterials; i++)
                materials.Add(ReadMaterial(scene->MMaterials[i], i));

            List<ImportedInstance> instances = [];
            CollectInstances(scene->MRootNode, Matrix4x4.CreateScale(scale), meshIndex, instances);
            MoveToOrigins(meshes, instances);
            var animations = ReadAnimations(scene);
            return new ImportedModel(meshes, meshMaterials, materials, instances, animations);
        }
        finally
        {
            assimp.ReleaseImport(scene);
        }
    }

    /// <summary>
    /// Puts the middle of a mesh at its origin if it is somewhere else entirely, and its instances where they looked the
    /// same before. OBJ files have no transforms, so all of their meshes are where they are in the whole model, and one
    /// used alone would be far from its entity. An origin in or at a mesh is left alone: it may be a hinge or a foot.
    /// </summary>
    internal static void MoveToOrigins(List<MeshSource> meshes, List<ImportedInstance> instances)
    {
        var middles = new Vector3[meshes.Count];
        for (var i = 0; i < meshes.Count; i++)
        {
            var mesh = meshes[i];
            if (mesh.Skin is not null || mesh.Positions.Length == 0) continue; // its bones say where it is
            var (min, max) = MeshCooker.Bounds(mesh);
            var tolerance = Vector3.Distance(min, max) * 0.1f;
            if (Vector3.Clamp(Vector3.Zero, min, max).Length() <= tolerance) continue;
            var middle = middles[i] = (min + max) / 2;
            foreach (ref var position in mesh.Positions.AsSpan()) position -= middle;
        }

        foreach (ref var instance in CollectionsMarshal.AsSpan(instances))
            instance = instance with { Transform = Matrix4x4.CreateTranslation(middles[instance.Mesh]) * instance.Transform };
    }

    private static MeshSource ReadMesh(Mesh* mesh, Node* rootNode, Matrix4x4 meshGlobal)
    {
        var count = (i32)mesh->MNumVertices;
        var positions = new ReadOnlySpan<Vector3>(mesh->MVertices, count).ToArray();
        var normals = mesh->MNormals == null ? null : new ReadOnlySpan<Vector3>(mesh->MNormals, count).ToArray();

        var indices = new u32[mesh->MNumFaces * 3];
        for (var f = 0; f < mesh->MNumFaces; f++)
        {
            var face = mesh->MFaces[f];
            for (var k = 0; k < 3; k++) indices[f * 3 + k] = face.MIndices[k];
        }

        var texCoords = TexCoords(mesh, 0, count);
        var tangents = mesh->MTangents == null || normals is null || texCoords is null
            ? null
            : Tangents(new ReadOnlySpan<Vector3>(mesh->MTangents, count), positions, normals, texCoords, indices);
        var skin = mesh->MNumBones > 0 ? ReadSkin(mesh, rootNode, meshGlobal, positions) : null;

        return new MeshSource
        {
            Name = mesh->MName.AsString,
            Positions = positions,
            Normals = normals,
            Tangents = tangents,
            TexCoords0 = texCoords,
            TexCoords1 = TexCoords(mesh, 1, count),
            Colors = mesh->MColors.Element0 == null ? null : new ReadOnlySpan<Vector4>(mesh->MColors.Element0, count).ToArray(),
            Indices = indices,
            Skin = skin,
        };
    }

    /// <summary>
    /// Extracts the skeleton hierarchy and normalized top-4 per-vertex weights for a rigged mesh.
    /// Ancestor nodes between a bone and the scene root are kept so intermediate pivots and scales animate cleanly.
    /// </summary>
    private static MeshSkinData ReadSkin(Mesh* mesh, Node* rootNode, Matrix4x4 meshGlobal, Vector3[] positions)
    {
        var boneCount = (i32)mesh->MNumBones;
        Dictionary<string, i32> assimpBoneByName = new(boneCount, StringComparer.Ordinal);
        for (var b = 0; b < boneCount; b++)
            assimpBoneByName.TryAdd(mesh->MBones[b]->MName.AsString, b);

        // Mark every scene node that is a bone or an ancestor of a bone.
        HashSet<nint> neededNodes = [];
        MarkNeededNodes(rootNode, assimpBoneByName, neededNodes);

        List<SkeletonBone> bones = [];
        Dictionary<string, i32> skeletonIndexByName = new(StringComparer.Ordinal);
        CollectSkeletonBones(rootNode, -1, neededNodes, assimpBoneByName, mesh, bones, skeletonIndexByName);

        // Fallback for any bone absent from the scene node tree.
        for (var b = 0; b < boneCount; b++)
        {
            var bone = mesh->MBones[b];
            var name = bone->MName.AsString;
            if (skeletonIndexByName.ContainsKey(name)) continue;

            var invBind = Matrix4x4.Transpose(bone->MOffsetMatrix);
            var bind = Matrix4x4.Invert(invBind, out var inverted) ? inverted : Matrix4x4.Identity;
            DecomposeTrs(bind, out var pos, out var rot, out var scl);
            skeletonIndexByName[name] = bones.Count;
            bones.Add(new SkeletonBone(name, -1, pos, rot, scl, invBind, Vector3.Zero, -1f));
        }

        // Accumulate top-4 influences per vertex.
        var vertexCount = positions.Length;
        var jointIndices = new u16[vertexCount * MeshSkinData.InfluencesPerVertex];
        var weights = new f32[vertexCount * MeshSkinData.InfluencesPerVertex];

        for (var b = 0; b < boneCount; b++)
        {
            var bone = mesh->MBones[b];
            var joint = (u16)skeletonIndexByName[bone->MName.AsString];
            for (var w = 0; w < bone->MNumWeights; w++)
            {
                var vw = bone->MWeights[w];
                if (vw.MVertexId >= (u32)vertexCount || vw.MWeight <= 0f) continue;

                var slot = (i32)vw.MVertexId * MeshSkinData.InfluencesPerVertex;
                // Find the smallest existing weight slot; replace it if the new weight is larger.
                var minSlot = slot;
                var minWeight = weights[slot];
                for (var k = 1; k < MeshSkinData.InfluencesPerVertex; k++)
                {
                    if (weights[slot + k] < minWeight)
                    {
                        minWeight = weights[slot + k];
                        minSlot = slot + k;
                    }
                }

                if (vw.MWeight > minWeight)
                {
                    jointIndices[minSlot] = joint;
                    weights[minSlot] = vw.MWeight;
                }
            }
        }

        // Normalize weights per vertex and compute bone-local bounding boxes for coarse culling.
        var defaultJoint = (u16)skeletonIndexByName[mesh->MBones[0]->MName.AsString];
        var boneMin = new Vector3[bones.Count];
        var boneMax = new Vector3[bones.Count];
        var boneHasVertices = new bool[bones.Count];
        Array.Fill(boneMin, new Vector3(f32.PositiveInfinity));
        Array.Fill(boneMax, new Vector3(f32.NegativeInfinity));

        for (var v = 0; v < vertexCount; v++)
        {
            var slot = v * MeshSkinData.InfluencesPerVertex;
            var sum = weights[slot] + weights[slot + 1] + weights[slot + 2] + weights[slot + 3];
            if (sum <= 0f)
            {
                jointIndices[slot] = defaultJoint;
                weights[slot] = 1f;
                jointIndices[slot + 1] = jointIndices[slot + 2] = jointIndices[slot + 3] = 0;
                weights[slot + 1] = weights[slot + 2] = weights[slot + 3] = 0f;
            }
            else
            {
                var inv = 1f / sum;
                for (var k = 0; k < MeshSkinData.InfluencesPerVertex; k++)
                    weights[slot + k] *= inv;
            }

            for (var k = 0; k < MeshSkinData.InfluencesPerVertex; k++)
            {
                if (weights[slot + k] <= 0.01f) continue;
                var joint = jointIndices[slot + k];
                var localPos = Vector3.Transform(positions[v], bones[joint].InverseBindMatrix);
                boneMin[joint] = Vector3.Min(boneMin[joint], localPos);
                boneMax[joint] = Vector3.Max(boneMax[joint], localPos);
                boneHasVertices[joint] = true;
            }
        }

        var boneRadiusSq = new f32[bones.Count];
        var boneCenters = new Vector3[bones.Count];
        for (var b = 0; b < bones.Count; b++)
        {
            if (boneHasVertices[b])
                boneCenters[b] = (boneMin[b] + boneMax[b]) * 0.5f;
        }

        for (var v = 0; v < vertexCount; v++)
        {
            var slot = v * MeshSkinData.InfluencesPerVertex;
            for (var k = 0; k < MeshSkinData.InfluencesPerVertex; k++)
            {
                if (weights[slot + k] <= 0.01f) continue;
                var joint = jointIndices[slot + k];
                var localPos = Vector3.Transform(positions[v], bones[joint].InverseBindMatrix);
                var distSq = Vector3.DistanceSquared(boneCenters[joint], localPos);
                if (distSq > boneRadiusSq[joint]) boneRadiusSq[joint] = distSq;
            }
        }

        for (var b = 0; b < bones.Count; b++)
        {
            if (!boneHasVertices[b]) continue;
            bones[b] = bones[b] with
            {
                BoundsCenter = boneCenters[b],
                BoundsRadius = MathF.Sqrt(boneRadiusSq[b]),
            };
        }

        var rootToMesh = Matrix4x4.Invert(meshGlobal, out var invMeshGlobal) ? invMeshGlobal : Matrix4x4.Identity;
        return new MeshSkinData(new SkeletonData(bones, rootToMesh), jointIndices, weights);
    }

    private static bool MarkNeededNodes(Node* node, Dictionary<string, i32> assimpBones, HashSet<nint> needed)
    {
        var keep = assimpBones.ContainsKey(node->MName.AsString);
        for (var i = 0; i < node->MNumChildren; i++)
        {
            if (MarkNeededNodes(node->MChildren[i], assimpBones, needed)) keep = true;
        }

        if (keep) needed.Add((nint)node);
        return keep;
    }

    private static void CollectSkeletonBones(
        Node* node,
        i32 parentIndex,
        HashSet<nint> neededNodes,
        Dictionary<string, i32> assimpBones,
        Mesh* mesh,
        List<SkeletonBone> bones,
        Dictionary<string, i32> skeletonIndexByName)
    {
        if (!neededNodes.Contains((nint)node)) return;

        var name = node->MName.AsString;
        var local = Matrix4x4.Transpose(node->MTransformation);
        DecomposeTrs(local, out var pos, out var rot, out var scl);
        var invBind = assimpBones.TryGetValue(name, out var assimpIndex)
            ? Matrix4x4.Transpose(mesh->MBones[assimpIndex]->MOffsetMatrix)
            : Matrix4x4.Identity;

        var myIndex = bones.Count;
        skeletonIndexByName.TryAdd(name, myIndex);
        bones.Add(new SkeletonBone(name, parentIndex, pos, rot, scl, invBind, Vector3.Zero, -1f));

        for (var i = 0; i < node->MNumChildren; i++)
            CollectSkeletonBones(node->MChildren[i], myIndex, neededNodes, assimpBones, mesh, bones, skeletonIndexByName);
    }

    private static void DecomposeTrs(Matrix4x4 matrix, out Vector3 position, out Quaternion rotation, out Vector3 scale)
    {
        if (Matrix4x4.Decompose(matrix, out scale, out rotation, out position))
        {
            rotation = Quaternion.Normalize(rotation);
            return;
        }

        position = matrix.Translation;
        rotation = Quaternion.Identity;
        scale = Vector3.One;
    }

    private static Matrix4x4[] CollectMeshNodeGlobals(Node* root, Matrix4x4 parent, i32 meshCount)
    {
        var result = new Matrix4x4[meshCount];
        Array.Fill(result, Matrix4x4.Identity);
        var found = new bool[meshCount];
        Visit(root, parent, result, found);
        return result;

        static void Visit(Node* node, Matrix4x4 parentMatrix, Matrix4x4[] globals, bool[] seen)
        {
            var global = Matrix4x4.Transpose(node->MTransformation) * parentMatrix;
            for (var i = 0; i < node->MNumMeshes; i++)
            {
                var idx = (i32)node->MMeshes[i];
                if (idx >= 0 && idx < globals.Length && !seen[idx])
                {
                    globals[idx] = global;
                    seen[idx] = true;
                }
            }

            for (var i = 0; i < node->MNumChildren; i++)
                Visit(node->MChildren[i], global, globals, seen);
        }
    }

    private static List<AnimationClipData> ReadAnimations(AssimpScene* scene)
    {
        List<AnimationClipData> clips = new((i32)scene->MNumAnimations);
        for (var a = 0; a < scene->MNumAnimations; a++)
        {
            var anim = scene->MAnimations[a];
            var name = anim->MName.AsString;
            if (string.IsNullOrWhiteSpace(name)) name = $"animation{a}";
            var ticksPerSecond = anim->MTicksPerSecond > 0 ? anim->MTicksPerSecond : 25.0;
            var duration = (f32)(anim->MDuration / ticksPerSecond);

            List<BoneChannel> channels = new((i32)anim->MNumChannels);
            for (var c = 0; c < anim->MNumChannels; c++)
            {
                var ch = anim->MChannels[c];
                var posCount = (i32)ch->MNumPositionKeys;
                var posTimes = new f32[posCount];
                var positions = new Vector3[posCount];
                for (var k = 0; k < posCount; k++)
                {
                    posTimes[k] = (f32)(ch->MPositionKeys[k].MTime / ticksPerSecond);
                    positions[k] = ch->MPositionKeys[k].MValue;
                }

                var rotCount = (i32)ch->MNumRotationKeys;
                var rotTimes = new f32[rotCount];
                var rotations = new Quaternion[rotCount];
                for (var k = 0; k < rotCount; k++)
                {
                    rotTimes[k] = (f32)(ch->MRotationKeys[k].MTime / ticksPerSecond);
                    var q = ch->MRotationKeys[k].MValue;
                    rotations[k] = Quaternion.Normalize(new Quaternion(q.X, q.Y, q.Z, q.W));
                }

                var sclCount = (i32)ch->MNumScalingKeys;
                var sclTimes = new f32[sclCount];
                var scales = new Vector3[sclCount];
                for (var k = 0; k < sclCount; k++)
                {
                    sclTimes[k] = (f32)(ch->MScalingKeys[k].MTime / ticksPerSecond);
                    scales[k] = ch->MScalingKeys[k].MValue;
                }

                channels.Add(new BoneChannel(ch->MNodeName.AsString, posTimes, positions, rotTimes, rotations, sclTimes,
                    scales));
            }

            clips.Add(new AnimationClipData(name, duration, channels));
        }

        return clips;
    }

    /// <summary>
    /// Adds the handedness that makes bitangents point up in the image, as normal maps with green up expect. It comes
    /// from the triangles because Assimp's bitangents don't agree: calculated ones point down, imported ones up.
    /// </summary>
    private static Vector4[] Tangents(ReadOnlySpan<Vector3> tangents, Vector3[] positions, Vector3[] normals,
        Vector2[] texCoords, u32[] indices)
    {
        // Per vertex, positive where its triangles show the image mirrored.
        var mirrored = new f32[positions.Length];
        for (var i = 0; i < indices.Length; i += 3)
        {
            var (a, b, c) = (indices[i], indices[i + 1], indices[i + 2]);
            var (uvB, uvC) = (texCoords[b] - texCoords[a], texCoords[c] - texCoords[a]);
            var uvWinding = MathF.Sign(uvB.X * uvC.Y - uvB.Y * uvC.X);
            var normal = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]) * uvWinding;
            foreach (var v in (ReadOnlySpan<u32>)[a, b, c]) mirrored[v] += Vector3.Dot(normal, normals[v]);
        }

        var result = new Vector4[positions.Length];
        for (var v = 0; v < result.Length; v++) result[v] = new Vector4(tangents[v], mirrored[v] > 0 ? -1 : 1);
        return result;
    }

    private static Vector2[]? TexCoords(Mesh* mesh, i32 channel, i32 count)
    {
        var source = mesh->MTextureCoords[channel];
        if (source == null) return null;
        var result = new Vector2[count];
        // Assimp has V pointing up in every format; textures are stored top row first.
        for (var v = 0; v < count; v++) result[v] = new Vector2(source[v].X, 1 - source[v].Y);
        return result;
    }

    private static ImportedMaterial ReadMaterial(Material* material, i32 index)
    {
        string? name = null, diffuse = null, normal = null, metallicRoughness = null;
        f32? metallic = null, roughness = null;
        var baseColor = Vector4.One;
        var opacity = 1f;
        string? alphaMode = null;
        for (var i = 0; i < material->MNumProperties; i++)
        {
            var property = material->MProperties[i];
            var data = new ReadOnlySpan<u8>(property->MData, (i32)property->MDataLength);
            switch (property->MKey.AsString)
            {
                case "?mat.name":
                    name = ReadString(data);
                    break;
                case "$clr.diffuse" when data.Length >= 12:
                    var rgb = MemoryMarshal.Cast<u8, f32>(data);
                    baseColor = new Vector4(rgb[0], rgb[1], rgb[2], data.Length >= 16 ? rgb[3] : 1);
                    break;
                case "$mat.opacity" when data.Length >= 4:
                    opacity = MemoryMarshal.Read<f32>(data);
                    break;
                case "$mat.metallicFactor" when data.Length >= 4:
                    metallic = MemoryMarshal.Read<f32>(data);
                    break;
                case "$mat.roughnessFactor" when data.Length >= 4:
                    roughness = MemoryMarshal.Read<f32>(data);
                    break;
                case "$mat.gltf.alphaMode":
                    alphaMode = ReadString(data);
                    break;
                case "$tex.file" when property->MSemantic == TextureTypeDiffuse && property->MIndex == 0:
                    diffuse = ReadString(data);
                    break;
                case "$tex.file" when property->MSemantic == TextureTypeNormals && property->MIndex == 0:
                    normal = ReadString(data);
                    break;
                case "$tex.file" when property->MSemantic == TextureTypeGltfMetallicRoughness && property->MIndex == 0:
                    metallicRoughness = ReadString(data);
                    break;
            }
        }

        // glTF has a mode, and its opacity is the base color's alpha again. Other formats only have the opacity.
        if (alphaMode is null) baseColor.W *= opacity;
        var transparent = alphaMode is null ? baseColor.W < 1 : alphaMode == "BLEND";
        return new ImportedMaterial(name ?? $"material{index}", baseColor, diffuse, normal, transparent, metallic,
            roughness, metallicRoughness);

        // aiString property data: u32 length, then UTF-8 bytes.
        static string ReadString(ReadOnlySpan<u8> data) =>
            Encoding.UTF8.GetString(data.Slice(4, BitConverter.ToInt32(data)));
    }

    private static void CollectInstances(Node* node, Matrix4x4 parent, i32[] meshIndex, List<ImportedInstance> instances)
    {
        // Assimp matrices are column-vector (translation in the last column); System.Numerics uses row vectors.
        var global = Matrix4x4.Transpose(node->MTransformation) * parent;
        for (var i = 0; i < node->MNumMeshes; i++)
        {
            if (meshIndex[node->MMeshes[i]] is var mesh and >= 0)
                instances.Add(new ImportedInstance(mesh, global));
        }

        for (var i = 0; i < node->MNumChildren; i++)
            CollectInstances(node->MChildren[i], global, meshIndex, instances);
    }
}
