using System.Text;
using Engine.Common.Core.Assets;
using MemoryPack;
using Xunit;

namespace Tests.Common.Assets;

public sealed class BlobHashTests
{
    // FIPS 180-2 test vector for "abc".
    private const string AbcSha256 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

    [Fact]
    public void Compute_matches_the_standard_sha256_vector()
    {
        Assert.Equal(AbcSha256, BlobHash.Compute("abc"u8).ToString());
    }

    [Fact]
    public void Parse_round_trips_and_rejects_bad_input()
    {
        var hash = BlobHash.Parse(AbcSha256);
        Assert.Equal(BlobHash.Compute("abc"u8), hash);
        Assert.Equal(hash, BlobHash.Parse(AbcSha256.ToUpperInvariant()));

        Assert.False(BlobHash.TryParse(AbcSha256.AsSpan(..^1), out _));
        Assert.False(BlobHash.TryParse(AbcSha256[..^1] + "g", out _));
        Assert.Throws<FormatException>(() => BlobHash.Parse("abc"));
    }

    [Fact]
    public void Hash_and_id_survive_memorypack()
    {
        var hash = BlobHash.Compute(Encoding.UTF8.GetBytes("payload"));
        var id = AssetId.New();

        Assert.Equal(hash, MemoryPackSerializer.Deserialize<BlobHash>(MemoryPackSerializer.Serialize(hash)));
        Assert.Equal(id, MemoryPackSerializer.Deserialize<AssetId>(MemoryPackSerializer.Serialize(id)));
    }

    [Fact]
    public void AssetId_prints_32_hex_digits_and_parses_back()
    {
        var id = AssetId.New();
        var text = id.ToString();

        Assert.Equal(32, text.Length);
        Assert.Equal(id, AssetId.Parse(text));
        Assert.False(id.IsEmpty);
        Assert.True(default(AssetId).IsEmpty);
    }
}
