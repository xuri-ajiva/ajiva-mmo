using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using MemoryPack;

namespace Engine.Common.Core.Assets;

/// <summary>
/// Stable identity of an asset. It stays the same when the asset's content changes, so components and prefabs refer
/// to assets by it. <c>default</c> means "no asset". Stored as two <see cref="u64"/> words (little-endian order,
/// matching <see cref="u128"/> on x64) so struct alignment is identical across x64 and WASM32.
/// </summary>
[MemoryPackable]
public readonly partial record struct AssetId(u64 Lo, u64 Hi)
{
    public AssetId(u128 value) : this((u64)value, (u64)(value >> 64)) { }

    [MemoryPackIgnore]
    public u128 Value => new(Hi, Lo);

    public bool IsEmpty => (Lo | Hi) == 0;

    /// <summary>A new random id; collisions are as unlikely as for a random GUID.</summary>
    public static AssetId New()
    {
        Span<u8> bytes = stackalloc u8[16];
        RandomNumberGenerator.Fill(bytes);
        return new AssetId(
            BinaryPrimitives.ReadUInt64LittleEndian(bytes),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]));
    }

    /// <summary>
    /// The id derived from a source key, such as <c>sponza/texture/Textures/Floor/Floor_Diffuse.tif#Color</c>, so
    /// cooking the same source again gives the same ids and a new revision instead of new assets.
    /// </summary>
    public static AssetId FromKey(string key)
    {
        Span<u8> digest = stackalloc u8[SHA256.HashSizeInBytes];
        SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("ajiva-asset:" + key), digest);
        return new AssetId(
            BinaryPrimitives.ReadUInt64LittleEndian(digest),
            BinaryPrimitives.ReadUInt64LittleEndian(digest[8..]));
    }

    /// <summary>32 lowercase hex digits.</summary>
    public override string ToString() => $"{Hi:x16}{Lo:x16}";

    public static AssetId Parse(ReadOnlySpan<char> text) =>
        new(u128.Parse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
}
