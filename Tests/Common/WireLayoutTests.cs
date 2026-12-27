using System.Reflection;
using System.Runtime.CompilerServices;
using Engine.Common.Core.Assets;
using Engine.Server.Core.Assets;
using Xunit;

namespace Tests.Common;

/// <summary>
/// Structs without references are copied as raw memory into messages and blobs, so their layout must not depend on the
/// platform. x64 and browser-wasm agree on everything up to 8-byte alignment; they differ for <see cref="UInt128"/>
/// and <see cref="Int128"/> (aligned to 16 and 8) and for pointer-sized fields.
/// </summary>
public sealed class WireLayoutTests
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Type[] PlatformDependent =
        [typeof(UInt128), typeof(Int128), typeof(nint), typeof(nuint)];

    public static TheoryData<Type> RawStructs() =>
    [
        .. new[] { typeof(AssetId).Assembly, typeof(DdsFile).Assembly }
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type is { IsValueType: true, IsEnum: false, IsByRefLike: false, ContainsGenericParameters: false }
                           && !type.IsDefined(typeof(CompilerGeneratedAttribute))
                           && !HasReferences(type)),
    ];

    [Theory]
    [MemberData(nameof(RawStructs))]
    public void A_raw_struct_has_the_same_layout_on_every_platform(Type type) =>
        Assert.DoesNotContain(Fields(type), PlatformDependent.Contains);

    private static bool HasReferences(Type type) => (bool)typeof(RuntimeHelpers)
        .GetMethod(nameof(RuntimeHelpers.IsReferenceOrContainsReferences))!.MakeGenericMethod(type).Invoke(null, null)!;

    private static IEnumerable<Type> Fields(Type type) => type.GetFields(Instance)
        .Select(field => field.FieldType)
        .Where(field => field != type)
        .SelectMany(field => field.IsPrimitive || field.IsEnum ? [field] : Fields(field).Prepend(field));
}
