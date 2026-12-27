using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Engine.Common.Core.Assets;
using MemoryPack;
using Xunit;

namespace Tests.Common.Assets;

public sealed class PaddingFreeTests
{
    [Fact]
    public void Unused_bytes_of_nullable_values_are_not_written()
    {
        var clean = new LevelFog(Enabled: null, Density: 0.5f, Height: null);
        var dirty = new LevelFog(Enabled: Dirty<bool>(null), Density: Dirty<f32>(0.5f), Height: Dirty<f32>(null));

        Assert.Equal(MemoryPackSerializer.Serialize(clean), MemoryPackSerializer.Serialize(dirty));
        Assert.Equal(clean, MemoryPackSerializer.Deserialize<LevelFog>(MemoryPackSerializer.Serialize(dirty)));
    }

    [Fact]
    public void Every_nullable_value_in_a_blob_is_padding_free()
    {
        var members = typeof(LevelRenderData).Assembly.GetTypes()
            .Where(type => type.Namespace == typeof(LevelRenderData).Namespace && type.GetCustomAttribute<MemoryPackableAttribute>() is not null)
            .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            .Where(property => Nullable.GetUnderlyingType(property.PropertyType) is not null).ToList();

        Assert.NotEmpty(members);
        Assert.All(members, member => Assert.Contains(member.GetCustomAttributes(), attribute =>
            attribute.GetType() == typeof(PaddingFreeAttribute<>).MakeGenericType(Nullable.GetUnderlyingType(member.PropertyType)!)));
    }

    private static T? Dirty<T>(T? value) where T : unmanaged
    {
        T? dirty = default;
        var bytes = MemoryMarshal.CreateSpan(ref Unsafe.As<T?, u8>(ref dirty), Unsafe.SizeOf<T?>());
        bytes.Fill(0xAB);
        bytes[0] = value is null ? (u8)0 : (u8)1;
        if (value is { } present) MemoryMarshal.Write(bytes[(bytes.Length - Unsafe.SizeOf<T>())..], present);
        return dirty;
    }
}
