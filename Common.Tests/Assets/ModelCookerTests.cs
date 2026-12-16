using Common.Assets;
using MemoryPack;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Common.Assets.Cooking;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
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
        using (var leaf = new Image<Rgba32>(8, 8, new Rgba32(10, 200, 10, 255)))
        {
            for (var x = 0; x < 8; x++) leaf[x, 0] = new Rgba32(0, 0, 0, alpha);
            leaf.SaveAsPng(Path.Combine(_folder, "leaf.png"));
        }

        File.WriteAllText(Path.Combine(_folder, "plant.mtl"), "newmtl Leaf\nKd 1 1 1\nmap_Kd leaf.png\n");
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
}
