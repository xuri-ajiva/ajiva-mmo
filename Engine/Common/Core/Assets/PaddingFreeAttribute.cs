using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MemoryPack;

namespace Engine.Common.Core.Assets;

/// <summary>
/// Writes a nullable number with zeros in the bytes between its flag and its value, and as the value of null. MemoryPack
/// alone copies them from memory, where they can be anything, so the same data would get another
/// <see cref="BlobHash"/> each time. The layout is the same. Every nullable value in a blob needs this.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class PaddingFreeAttribute<T> : MemoryPackCustomFormatterAttribute<PaddingFreeFormatter<T>, T?> where T : unmanaged
{
    private static readonly PaddingFreeFormatter<T> Formatter = new();

    public override PaddingFreeFormatter<T> GetFormatter() => Formatter;
}

/// <inheritdoc cref="PaddingFreeAttribute{T}"/>
public sealed class PaddingFreeFormatter<T> : MemoryPackFormatter<T?> where T : unmanaged
{
    public override void Serialize<TBufferWriter>(ref MemoryPackWriter<TBufferWriter> writer, scoped ref T? value)
    {
        var size = Unsafe.SizeOf<T?>();
        var bytes = MemoryMarshal.CreateSpan(ref writer.GetSpanReference(size), size);
        bytes.Clear();
        if (value is { } present)
        {
            bytes[0] = 1;
            MemoryMarshal.Write(bytes[(size - Unsafe.SizeOf<T>())..], present);
        }

        writer.Advance(size);
    }

    public override void Deserialize(ref MemoryPackReader reader, scoped ref T? value) => reader.DangerousReadUnmanaged(out value);
}
