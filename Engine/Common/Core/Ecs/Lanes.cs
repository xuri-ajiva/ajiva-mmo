using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Engine.Interception;

namespace Engine.Common.Core.Ecs;

/// <summary>
/// Moves components between their structs and <see cref="Vector{T}"/>s that hold one field of several entities, one per
/// lane, so a <see cref="PageJob"/> can compute on <c>Vector&lt;f32&gt;.Count</c> entities at once.
/// </summary>
[ExcludeFromInterception]
public static class Lanes
{
    /// <summary>Lane n has only bit n set.</summary>
    private static readonly Vector<i32> LaneBits =
        new([.. Enumerable.Range(0, Vector<i32>.Count).Select(lane => 1 << lane)]);

    /// <summary>All bits set in the lanes of the entities in <paramref name="entities"/>, from bit <paramref name="first"/> on.</summary>
    /// <remarks>At most 32 lanes, which is 1024 bit vectors.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector<i32> Mask(u64 entities, i32 first) =>
        Vector.Equals(new Vector<i32>((i32)(entities >> first)) & LaneBits, LaneBits);

    /// <summary>The reverse of <see cref="Mask"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static u64 Bits(Vector<i32> mask, i32 first) => (u64)(u32)Vector.Sum(mask & LaneBits) << first;

    /// <summary>
    /// Reads four neighbouring fields of each entity. <paramref name="fields"/> starts at the first entity's first field,
    /// and the next entity's is <paramref name="stride"/> floats further.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Load(ReadOnlySpan<f32> fields, i32 stride, out Vector<f32> x, out Vector<f32> y,
        out Vector<f32> z, out Vector<f32> w)
    {
        if (Vector<f32>.Count == 8 && Avx.IsSupported)
        {
            _ = fields[7 * stride + 3];
            ref var at = ref MemoryMarshal.GetReference(fields);
            Transpose(Rows(ref at, 0, stride), Rows(ref at, 1, stride), Rows(ref at, 2, stride),
                Rows(ref at, 3, stride), out x, out y, out z, out w);
            return;
        }

        Span<f32> lanes = stackalloc f32[4 * Vector<f32>.Count];
        for (var lane = 0; lane < Vector<f32>.Count; lane++)
        {
            for (var field = 0; field < 4; field++)
                lanes[field * Vector<f32>.Count + lane] = fields[lane * stride + field];
        }

        x = new Vector<f32>(lanes);
        y = new Vector<f32>(lanes[Vector<f32>.Count..]);
        z = new Vector<f32>(lanes[(2 * Vector<f32>.Count)..]);
        w = new Vector<f32>(lanes[(3 * Vector<f32>.Count)..]);
    }

    /// <summary>Writes what <see cref="Load"/> reads, for components of exactly four floats.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Span<f32> fields, Vector<f32> x, Vector<f32> y, Vector<f32> z, Vector<f32> w)
    {
        if (Vector<f32>.Count == 8 && Avx.IsSupported)
        {
            _ = fields[31];
            ref var at = ref MemoryMarshal.GetReference(fields);
            Transpose(x.AsVector256(), y.AsVector256(), z.AsVector256(), w.AsVector256(),
                out var row0, out var row1, out var row2, out var row3);
            // Each row holds entity n in its lower and entity n + 4 in its upper half.
            Vector256.Create(row0.AsVector256().GetLower(), row1.AsVector256().GetLower()).StoreUnsafe(ref at, 0);
            Vector256.Create(row2.AsVector256().GetLower(), row3.AsVector256().GetLower()).StoreUnsafe(ref at, 8);
            Vector256.Create(row0.AsVector256().GetUpper(), row1.AsVector256().GetUpper()).StoreUnsafe(ref at, 16);
            Vector256.Create(row2.AsVector256().GetUpper(), row3.AsVector256().GetUpper()).StoreUnsafe(ref at, 24);
            return;
        }

        for (var lane = 0; lane < Vector<f32>.Count; lane++)
        {
            fields[lane * 4] = x[lane];
            fields[lane * 4 + 1] = y[lane];
            fields[lane * 4 + 2] = z[lane];
            fields[lane * 4 + 3] = w[lane];
        }
    }

    /// <summary>Entity <paramref name="row"/>'s four fields and those of the entity four further.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<f32> Rows(ref f32 at, i32 row, i32 stride) => Vector256.Create(
        Vector128.LoadUnsafe(ref at, (nuint)(row * stride)), Vector128.LoadUnsafe(ref at, (nuint)((row + 4) * stride)));

    /// <summary>Swaps rows and columns of the 4x4 matrices in both halves.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(Vector256<f32> a, Vector256<f32> b, Vector256<f32> c, Vector256<f32> d,
        out Vector<f32> x, out Vector<f32> y, out Vector<f32> z, out Vector<f32> w)
    {
        var (abLow, cdLow) = (Avx.UnpackLow(a, b), Avx.UnpackLow(c, d));
        var (abHigh, cdHigh) = (Avx.UnpackHigh(a, b), Avx.UnpackHigh(c, d));
        x = Avx.Shuffle(abLow, cdLow, 0x44).AsVector();
        y = Avx.Shuffle(abLow, cdLow, 0xEE).AsVector();
        z = Avx.Shuffle(abHigh, cdHigh, 0x44).AsVector();
        w = Avx.Shuffle(abHigh, cdHigh, 0xEE).AsVector();
    }
}
