using System.Buffers.Binary;
using System.Numerics;
using Common.Assets;
using Server.Common.Assets;
using Server.Common.Assets.Cooking;
using Xunit;

namespace Common.Tests.Assets;

/// <summary>Source readers (TIFF fallback, Unity materials) and the cook bookkeeping (session, catalog head).</summary>
public sealed class CookSourceTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ajiva-cook-" + Guid.NewGuid().ToString("N"));

    public CookSourceTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>A little-endian, uncompressed, interleaved TIFF with one strip.</summary>
    private static u8[] Tiff(i32 width, i32 height, i32 samples, u8[] pixels)
    {
        (u16 Tag, u16 Type, u32 Value)[] entries =
        [
            (256, 3, (u32)width), (257, 3, (u32)height), (259, 3, 1), (262, 3, 2), (273, 4, 0),
            (277, 3, (u32)samples), (278, 3, (u32)height), (279, 4, (u32)pixels.Length), (338, 3, 0),
        ];
        var ifdSize = 2 + entries.Length * 12 + 4;
        var dataOffset = 8 + ifdSize;
        var file = new u8[dataOffset + pixels.Length];
        "II"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(8), (u16)entries.Length);
        for (var i = 0; i < entries.Length; i++)
        {
            var (tag, type, value) = entries[i];
            var entry = file.AsSpan(10 + i * 12, 12);
            BinaryPrimitives.WriteUInt16LittleEndian(entry, tag);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], type);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], 1);
            var stored = tag == 273 ? (u32)dataOffset : value;
            if (type == 3) BinaryPrimitives.WriteUInt16LittleEndian(entry[8..], (u16)stored);
            else BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], stored);
        }

        pixels.CopyTo(file, dataOffset);
        return file;
    }

    [Fact]
    public void A_tiff_with_an_unspecified_fifth_sample_reads_as_rgba()
    {
        u8[] pixels = [10, 20, 30, 40, 99, 50, 60, 70, 80, 99];

        var (rgba, width, height) = UncompressedTiff.Read(Tiff(2, 1, 5, pixels));

        Assert.Equal((2, 1), (width, height));
        Assert.Equal([10, 20, 30, 40, 50, 60, 70, 80], rgba);
    }

    [Fact]
    public void Unity_materials_resolve_texture_guids_and_read_their_properties()
    {
        File.WriteAllText(Path.Combine(_folder, "Stone_Normal.tif"), "");
        File.WriteAllText(Path.Combine(_folder, "Stone_Normal.tif.meta"), "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\n");
        File.WriteAllText(Path.Combine(_folder, "Stone.mat.meta"), "fileFormatVersion: 2\nguid: ffffffffffffffffffffffffffffffff\n");
        File.WriteAllText(Path.Combine(_folder, "Stone.mat"), """
            Material:
              m_SavedProperties:
                m_TexEnvs:
                - _BaseColorMap:
                    m_Texture: {fileID: 0}
                - _NormalMap:
                    m_Texture: {fileID: 2800000, guid: 0123456789abcdef0123456789abcdef, type: 3}
                    m_Scale: {x: 1, y: 1}
                m_Floats:
                - _AlphaCutoffEnable: 1
                - _AlphaCutoff: 0.25
                - _SmoothnessRemapMin: 0.2
                m_Colors:
                - _BaseColor: {r: 0.5, g: 1, b: 1, a: 1}
            """);

        var material = new UnityMaterialLibrary(_folder).Find("stone");

        Assert.NotNull(material);
        Assert.Null(material.BaseColorMap);
        Assert.Equal(Path.Combine(_folder, "Stone_Normal.tif"), material.NormalMap);
        Assert.True(material.AlphaCutoffEnabled);
        Assert.Equal(0.25f, material.AlphaCutoff);
        Assert.Equal(new Vector2(0.2f, 1), material.SmoothnessRemap);
        Assert.Equal(new Vector4(0.5f, 1, 1, 1), material.BaseColor);
    }

    [Fact]
    public void A_session_writes_each_blob_once_and_builds_the_next_revision()
    {
        var store = new MemoryBlobStore();
        var first = new CookSession(store);
        var blob = first.WriteBlob(AssetChannels.Render, 0, [1, 2, 3]);
        var texture = new AssetEntry(AssetId.FromKey("t"), AssetType.Texture, "t", [blob], []);
        first.Add(texture);
        var revision1 = first.BuildCatalog(null);

        var second = new CookSession(store);
        second.WriteBlob(AssetChannels.Render, 0, [1, 2, 3]);
        second.Add(texture with { Name = "renamed" });
        var revision2 = second.BuildCatalog(revision1);

        Assert.Equal(3u, first.BytesWritten);
        Assert.Equal(0u, second.BytesWritten);
        Assert.Equal(2u, revision2.Revision);
        Assert.True(revision2.TryGet(texture.Id, out var replaced));
        Assert.Equal("renamed", replaced.Name);
        Assert.Throws<InvalidOperationException>(() => second.Add(texture));
    }

    [Fact]
    public void The_catalog_head_round_trips()
    {
        var store = new MemoryBlobStore();
        var head = Path.Combine(_folder, "head");
        var catalog = new AssetCatalog(4, [new AssetEntry(AssetId.FromKey("x"), AssetType.Level, "x", [], [])]);

        Assert.Null(CatalogHead.Load(store, head));
        var hash = CatalogHead.Save(store, head, catalog);

        Assert.Equal($"4 {hash}\n", File.ReadAllText(head));
        var loaded = CatalogHead.Load(store, head);
        Assert.NotNull(loaded);
        Assert.Equal(4u, loaded.Revision);
        Assert.True(loaded.TryGet(AssetId.FromKey("x"), out _));
    }

    [Fact]
    public void Asset_ids_from_keys_are_stable_and_distinct()
    {
        Assert.Equal(AssetId.FromKey("sponza/level"), AssetId.FromKey("sponza/level"));
        Assert.NotEqual(AssetId.FromKey("sponza/level"), AssetId.FromKey("sponza/levels"));
    }
}
