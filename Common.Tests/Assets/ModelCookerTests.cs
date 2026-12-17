using Common.Assets;
using MemoryPack;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Common.Assets.Cooking;
using Xunit;

namespace Common.Tests.Assets;

public sealed class ModelCookerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ajiva-model-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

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
        var session = new CookSession(new MemoryBlobStore());

        new ModelCooker(session, new SourceFiles(_folder), null, NullLogger.Instance).Cook(
            Path.Combine(_folder, "plant.obj"), new ModelCookOptions("plant", new VertexLayout(12, [
                new VertexElement("Position", VertexElementFormat.Float32x3, 0),
            ])));

        var blob = session.Entries.Single(entry => entry.Type == AssetType.Material).Blobs.Single();
        using var stream = session.Store.OpenRead(blob.Hash)!;
        var bytes = new u8[blob.Size];
        stream.ReadExactly(bytes);
        var material = MemoryPackSerializer.Deserialize<MaterialData>(bytes)!;
        Assert.Equal((mode, doubleSided), (material.AlphaMode, material.DoubleSided));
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
