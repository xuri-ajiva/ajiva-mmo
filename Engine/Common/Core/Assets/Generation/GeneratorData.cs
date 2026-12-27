using System.Numerics;
using Engine.Common.Core.Ecs;
using MemoryPack;

namespace Engine.Common.Core.Assets.Generation;

/// <summary>
/// The blob of an <see cref="AssetType.Generator"/> asset: a generator and what a level set for it. It has all that
/// generating needs, so with a seed every client and server makes the same level of it by itself.
/// </summary>
/// <param name="Values">Of the fields that are set.</param>
/// <param name="Shapes">What the assets in slots for geometry are made of.</param>
[MemoryPackable]
public sealed partial record GeneratorData(string Generator, IReadOnlyList<GeneratorValue> Values, IReadOnlyList<GeneratorShape> Shapes);

/// <param name="Number">Of a <see cref="NumberField"/>, or 0 and 1 for a <see cref="FlagField"/>.</param>
/// <param name="Assets">Of a <see cref="SlotField"/>.</param>
[MemoryPackable]
public sealed partial record GeneratorValue(string Field, f32 Number, IReadOnlyList<AssetId> Assets);

/// <summary>A mesh, or a prefab as fixed geometry. A copy of the prefab, as when a level bakes one.</summary>
[MemoryPackable]
public sealed partial record GeneratorShape(AssetId Asset, IReadOnlyList<GeneratorPart> Parts)
{
    /// <summary>Around all parts.</summary>
    [MemoryPackIgnore]
    public (Vector3 Min, Vector3 Max) Bounds
    {
        get
        {
            var (min, max) = (new Vector3(f32.PositiveInfinity), new Vector3(f32.NegativeInfinity));
            foreach (var part in Parts)
            {
                var (partMin, partMax) = part.BoundsIn(Matrix4x4.Identity);
                (min, max) = (Vector3.Min(min, partMin), Vector3.Max(max, partMax));
            }

            return Parts.Count == 0 ? default : (min, max);
        }
    }
}

/// <param name="Material">Empty for a mesh by itself, which is placed with one.</param>
/// <param name="IsBody">Whether the prefab gives this part a body, such as a tree its trunk but not its leaves.</param>
[MemoryPackable]
public readonly partial record struct GeneratorPart(AssetId Mesh, AssetId Material, Matrix4x4 Transform, Vector3 BoundsMin,
    Vector3 BoundsMax, ShadowCasting Shadows, bool IsBody)
{
    /// <summary>The axis-aligned box around the part where <paramref name="place"/> puts it.</summary>
    public (Vector3 Min, Vector3 Max) BoundsIn(in Matrix4x4 place)
    {
        var transform = Transform * place;
        var center = Vector3.Transform((BoundsMin + BoundsMax) / 2, transform);
        var half = (BoundsMax - BoundsMin) / 2;
        var reach = Vector3.Abs(new Vector3(transform.M11, transform.M12, transform.M13) * half.X) +
                    Vector3.Abs(new Vector3(transform.M21, transform.M22, transform.M23) * half.Y) +
                    Vector3.Abs(new Vector3(transform.M31, transform.M32, transform.M33) * half.Z);
        return (center - reach, center + reach);
    }
}
