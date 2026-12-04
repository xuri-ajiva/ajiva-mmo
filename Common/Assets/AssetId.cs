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

    /// <summary>32 lowercase hex digits.</summary>
    public override string ToString() => Value.ToString("x32", CultureInfo.InvariantCulture);

    public static AssetId Parse(ReadOnlySpan<char> text) =>
        new(u128.Parse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
}
