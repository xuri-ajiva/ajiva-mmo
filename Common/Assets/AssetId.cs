using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using MemoryPack;

namespace Common.Assets;

/// <summary>
/// Stable identity of an asset. It stays the same when the asset's content changes, so components and prefabs refer
/// to assets by it. <c>default</c> means "no asset".
/// </summary>
[MemoryPackable]
public readonly partial record struct AssetId(u128 Value)
{
    public bool IsEmpty => Value == u128.Zero;

    /// <summary>A new random id; collisions are as unlikely as for a random GUID.</summary>
    public static AssetId New()
    {
        Span<u8> bytes = stackalloc u8[16];
        RandomNumberGenerator.Fill(bytes);
        return new AssetId(BinaryPrimitives.ReadUInt128LittleEndian(bytes));
    }

    /// <summary>
    /// The id derived from a source key, such as <c>sponza/texture/Textures/Floor/Floor_Diffuse.tif#Color</c>, so
    /// cooking the same source again gives the same ids and a new revision instead of new assets.
    /// </summary>
    public static AssetId FromKey(string key)
    {
        Span<u8> digest = stackalloc u8[SHA256.HashSizeInBytes];
        SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("ajiva-asset:" + key), digest);
        return new AssetId(BinaryPrimitives.ReadUInt128LittleEndian(digest));
    }

    /// <summary>32 lowercase hex digits.</summary>
    public override string ToString() => Value.ToString("x32", CultureInfo.InvariantCulture);

    public static AssetId Parse(ReadOnlySpan<char> text) =>
        new(u128.Parse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
}
