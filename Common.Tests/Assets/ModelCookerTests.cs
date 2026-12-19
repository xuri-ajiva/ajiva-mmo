using System.Buffers.Binary;
using Common.Assets;
using MemoryPack;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Common.Assets.Cooking;
using Xunit;

namespace Common.Tests.Assets;

public sealed class ModelCookerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ajiva-model-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData("d 0.25", 0.25f, AlphaMode.Blend)]
    [InlineData("d 1", 1f, AlphaMode.Opaque)]
    [InlineData("", 1f, AlphaMode.Opaque)]
    public void A_material_that_isnt_fully_opaque_is_blended(string opacity, f32 alpha, AlphaMode mode)
    {
        File.WriteAllText(Path.Combine(_folder, "pane.mtl"), $"newmtl Glass\nKd 0.5 1 1\n{opacity}\n");
        File.WriteAllText(Path.Combine(_folder, "pane.obj"),
            "mtllib pane.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nvn 0 0 1\nusemtl Glass\nf 1//1 2//1 3//1\n");

        var material = Assert.Single(ModelImporter.Import(Path.Combine(_folder, "pane.obj")).Materials,
            material => material.Name == "Glass");

        Assert.Equal(alpha, material.BaseColor.W);
        Assert.Equal(mode == AlphaMode.Blend, material.Transparent);
        Assert.Equal(mode, CookMaterial("pane.obj").AlphaMode);
    }

    [Theory]
    [InlineData(0, AlphaMode.Mask, true)]
    [InlineData(255, AlphaMode.Opaque, false)]
    public void A_model_without_alpha_modes_gets_cutouts_from_its_texture(u8 alpha, AlphaMode mode, bool doubleSided)
    {
        WriteRgbaTga(Path.Combine(_folder, "leaf.tga"), 8, 8, (x, y) =>
            y == 0 ? ((u8)0, (u8)0, (u8)0, alpha) : ((u8)10, (u8)200, (u8)10, (u8)255));

        File.WriteAllText(Path.Combine(_folder, "plant.mtl"), "newmtl Leaf\nKd 1 1 1\nmap_Kd leaf.tga\n");
        File.WriteAllText(Path.Combine(_folder, "plant.obj"),
            "mtllib plant.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nvt 0 0\nvt 1 0\nvt 0 1\nvn 0 0 1\nusemtl Leaf\nf 1/1/1 2/2/1 3/3/1\n");

        var material = CookMaterial("plant.obj");

        Assert.Equal((mode, doubleSided), (material.AlphaMode, material.DoubleSided));
    }

    [Theory]
    [InlineData("Pm 1\nPr 0.25", 1f, 0.25f)]
    [InlineData("", 0f, 0.5f)]
    public void A_model_is_plain_plastic_unless_it_says_otherwise(string pbr, f32 metallic, f32 roughness)
    {
        File.WriteAllText(Path.Combine(_folder, "bowl.mtl"), $"newmtl Bowl\nKd 1 1 1\n{pbr}\n");
        File.WriteAllText(Path.Combine(_folder, "bowl.obj"),
            "mtllib bowl.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nvn 0 0 1\nusemtl Bowl\nf 1//1 2//1 3//1\n");

        var material = CookMaterial("bowl.obj");

        Assert.Equal((metallic, roughness), (material.MetallicFactor, material.RoughnessFactor));
    }

    [Fact]
    public void A_gltf_model_keeps_its_metalness_and_roughness()
    {
        WriteRgbaTga(Path.Combine(_folder, "mr.tga"), 8, 8, (_, _) => ((u8)0, (u8)128, (u8)255, (u8)255));
        var positions = new u8[36];
        BinaryPrimitives.WriteSingleLittleEndian(positions.AsSpan(12), 1);
        BinaryPrimitives.WriteSingleLittleEndian(positions.AsSpan(28), 1);
        File.WriteAllText(Path.Combine(_folder, "bowl.gltf"), $$"""
            {
              "asset": { "version": "2.0" },
              "scene": 0, "scenes": [{ "nodes": [0] }], "nodes": [{ "mesh": 0 }],
              "meshes": [{ "primitives": [{ "attributes": { "POSITION": 0 }, "material": 0 }] }],
              "materials": [{ "name": "Bowl", "pbrMetallicRoughness": {
                "metallicFactor": 0.75, "roughnessFactor": 0.25, "metallicRoughnessTexture": { "index": 0 } } }],
              "textures": [{ "source": 0 }], "images": [{ "uri": "mr.tga" }],
              "buffers": [{ "byteLength": 36, "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String(positions)}}" }],
              "bufferViews": [{ "buffer": 0, "byteLength": 36 }],
              "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [0, 0, 0], "max": [1, 1, 0] }]
            }
            """);

        var material = CookMaterial("bowl.gltf");

        Assert.Equal((0.75f, 0.25f), (material.MetallicFactor, material.RoughnessFactor));
        Assert.NotEqual(default, material.MetallicRoughnessTexture);
    }

    /// <summary>Cooks a model with one material and returns that.</summary>
    private MaterialData CookMaterial(string model)
    {
        var session = new CookSession(new MemoryBlobStore());
        new ModelCooker(session, new SourceFiles(_folder), null, NullLogger.Instance).Cook(
            Path.Combine(_folder, model), new ModelCookOptions("model", new VertexLayout(12, [
                new VertexElement("Position", VertexElementFormat.Float32x3, 0),
            ])));

        var blob = session.Entries.Single(entry => entry.Type == AssetType.Material).Blobs.Single();
        using var stream = session.Store.OpenRead(blob.Hash)!;
        var bytes = new u8[blob.Size];
        stream.ReadExactly(bytes);
        return MemoryPackSerializer.Deserialize<MaterialData>(bytes)!;
    }

    [Fact]
    public void Missing_mtl_warns_by_default_and_fails_in_strict_mode()
    {
        var objPath = Path.Combine(_folder, "broken.obj");
        File.WriteAllText(objPath,
            "mtllib missing.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nvt 0 0\nvt 1 0\nvt 0 1\nvn 0 0 1\nusemtl Ghost\nf 1/1/1 2/2/1 3/3/1\n");
        var layout = new VertexLayout(12, [new VertexElement("Position", VertexElementFormat.Float32x3, 0)]);

        var logger = new CaptureLogger();
        var session = new CookSession(new MemoryBlobStore());
        new ModelCooker(session, new SourceFiles(_folder), null, logger).Cook(
            objPath, new ModelCookOptions("broken", layout));

        Assert.Contains(logger.Warnings, message => message.Contains("missing.mtl"));

        var strictSession = new CookSession(new MemoryBlobStore());
        var error = Assert.Throws<InvalidDataException>(() =>
            new ModelCooker(strictSession, new SourceFiles(_folder), null, NullLogger.Instance).Cook(
                objPath, new ModelCookOptions("broken", layout, TreatWarningsAsErrors: true)));
        Assert.Contains("missing.mtl", error.Message);
    }

    [Fact]
    public void Missing_texture_fails_in_strict_mode()
    {
        File.WriteAllText(Path.Combine(_folder, "missing_tex.mtl"), "newmtl Brick\nKd 1 1 1\nmap_Kd nonexistent.png\n");
        var objPath = Path.Combine(_folder, "missing_tex.obj");
        File.WriteAllText(objPath,
            "mtllib missing_tex.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nvt 0 0\nvt 1 0\nvt 0 1\nvn 0 0 1\nusemtl Brick\nf 1/1/1 2/2/1 3/3/1\n");
        var layout = new VertexLayout(12, [new VertexElement("Position", VertexElementFormat.Float32x3, 0)]);

        var session = new CookSession(new MemoryBlobStore());
        var error = Assert.Throws<InvalidDataException>(() =>
            new ModelCooker(session, new SourceFiles(_folder), null, NullLogger.Instance).Cook(
                objPath, new ModelCookOptions("missing_tex", layout, TreatWarningsAsErrors: true)));
        Assert.Contains("nonexistent.png", error.Message);
    }

    private sealed class CaptureLogger : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    private static void WriteRgbaTga(string path, i32 width, i32 height, Func<i32, i32, (u8 R, u8 G, u8 B, u8 A)> pixel)
    {
        var data = new u8[18 + width * height * 4];
        data[2] = 2; // uncompressed true-color
        data[12] = (u8)(width & 0xff);
        data[13] = (u8)((width >> 8) & 0xff);
        data[14] = (u8)(height & 0xff);
        data[15] = (u8)((height >> 8) & 0xff);
        data[16] = 32; // 32 bpp BGRA
        data[17] = 0x28; // top-left origin, 8-bit alpha
        var offset = 18;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var (r, g, b, a) = pixel(x, y);
                data[offset++] = b;
                data[offset++] = g;
                data[offset++] = r;
                data[offset++] = a;
            }

        File.WriteAllBytes(path, data);
    }
}
