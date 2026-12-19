using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Silk.NET.Assimp;
using AssimpScene = Silk.NET.Assimp.Scene;

namespace Server.Common.Assets.Cooking;

/// <param name="BaseColorTexture">Path as written in the model file; resolve it with a <see cref="SourceFiles"/>.</param>
/// <param name="Transparent">Whether the file wants the material blended: its opacity is below 1, or glTF says so.</param>
/// <param name="Metallic">Null if the file doesn't say.</param>
/// <param name="Roughness">Null if the file doesn't say.</param>
/// <param name="MetallicRoughnessTexture">Multiplies the two above: roughness in green, metalness in blue.</param>
public sealed record ImportedMaterial(string Name, Vector4 BaseColor, string? BaseColorTexture, string? NormalTexture,
    bool Transparent = false, f32? Metallic = null, f32? Roughness = null, string? MetallicRoughnessTexture = null);

/// <param name="Transform">Model to world, row vectors, with the import scale applied.</param>
public readonly record struct ImportedInstance(i32 Mesh, Matrix4x4 Transform);

public sealed record ImportedModel(
    IReadOnlyList<MeshSource> Meshes,
    IReadOnlyList<i32> MeshMaterials,
    IReadOnlyList<ImportedMaterial> Materials,
    IReadOnlyList<ImportedInstance> Instances);

/// <summary>Imports a model file (FBX, OBJ, glTF, ...) through Assimp into triangle meshes, materials and instances.</summary>
public static unsafe class ModelImporter
{
    private const PostProcessSteps Steps = PostProcessSteps.Triangulate | PostProcessSteps.CalculateTangentSpace
        | PostProcessSteps.JoinIdenticalVertices | PostProcessSteps.GenerateSmoothNormals
        | PostProcessSteps.SortByPrimitiveType | PostProcessSteps.ImproveCacheLocality;

    // Assimp texture types used in $tex.file property semantics.
    private const u32 TextureTypeDiffuse = 1;
    private const u32 TextureTypeNormals = 6;
    private const u32 TextureTypeGltfMetallicRoughness = 27;

    /// <param name="scale">Applied to every instance, for example 0.01 for a model authored in centimetres.</param>
    public static ImportedModel Import(string path, f32 scale = 1f)
    {
        if (!System.IO.File.Exists(path)) throw new FileNotFoundException("Model not found.", path);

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
                meshes.Add(ReadMesh(mesh));
                meshMaterials.Add((i32)mesh->MMaterialIndex);
            }

            List<ImportedMaterial> materials = [];
            for (var i = 0; i < scene->MNumMaterials; i++)
                materials.Add(ReadMaterial(scene->MMaterials[i], i));

            List<ImportedInstance> instances = [];
            CollectInstances(scene->MRootNode, Matrix4x4.CreateScale(scale), meshIndex, instances);
            return new ImportedModel(meshes, meshMaterials, materials, instances);
        }
        finally
        {
            assimp.ReleaseImport(scene);
        }
    }

    private static MeshSource ReadMesh(Mesh* mesh)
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
        };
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
