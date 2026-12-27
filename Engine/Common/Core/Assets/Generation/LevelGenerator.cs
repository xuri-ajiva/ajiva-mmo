using System.Numerics;

namespace Engine.Common.Core.Assets.Generation;

/// <summary>
/// Code that makes a level from a seed and what a level source sets for its <see cref="Fields"/>. It runs in the cook,
/// or on every server and client that comes near (<c>"generate": "load"</c>).
/// <para>All of them must get the same, so what it decides may depend only on its input and the random numbers it is
/// given: no clock, no <see cref="Random"/>, no order of a hash set. Plain arithmetic on floats is the same everywhere,
/// but <see cref="MathF"/>'s functions are not (use <see cref="GeneratorMath"/>), nor are those of
/// <see cref="Vector3"/> that sum up products, such as its dot product.</para>
/// </summary>
/// <remarks>One instance generates for every level, on several threads.</remarks>
public abstract class LevelGenerator
{
    /// <summary>What level sources call it.</summary>
    public abstract string Name { get; }

    public abstract IReadOnlyList<GeneratorField> Fields { get; }

    /// <summary>What it can fill at most, whatever the seed. Levels are streamed by it.</summary>
    public abstract (Vector3 Min, Vector3 Max) Bounds(GeneratorInput input);

    public abstract void Generate(GeneratorInput input, GeneratorRandom random, GeneratedLevel level);
}

/// <summary>What a level set for a generator, with the initial values of the fields it left out.</summary>
public sealed class GeneratorInput(GeneratorData data)
{
    private readonly Dictionary<string, GeneratorValue> _values = data.Values.ToDictionary(value => value.Field, StringComparer.OrdinalIgnoreCase);

    public f32 this[NumberField field] => _values.TryGetValue(field.Name, out var value) ? value.Number : field.Initial;
    public bool this[FlagField field] => _values.TryGetValue(field.Name, out var value) ? value.Number != 0 : field.Initial;
    public IReadOnlyList<AssetId> this[SlotField field] => _values.TryGetValue(field.Name, out var value) ? value.Assets : [];

    public i32 Whole(NumberField field) => (i32)this[field];

    /// <summary>What is in a slot for one asset; empty if nothing is.</summary>
    public AssetId One(SlotField field) => this[field] is [var first, ..] ? first : default;

    /// <summary>Around what is in a slot for geometry, in its own space.</summary>
    public (Vector3 Min, Vector3 Max) BoundsOf(AssetId geometry) =>
        data.Shapes.FirstOrDefault(shape => shape.Asset == geometry)?.Bounds
        ?? throw new InvalidDataException($"Asset {geometry} is in none of the generator's slots for geometry.");

    /// <summary>What to scale the geometry by for it to get this size.</summary>
    /// <exception cref="InvalidDataException">It is flat.</exception>
    public Vector3 ScaleTo(AssetId geometry, Vector3 size)
    {
        var (min, max) = BoundsOf(geometry);
        var own = max - min;
        return own is { X: > 0, Y: > 0, Z: > 0 }
            ? size / own
            : throw new InvalidDataException($"Asset {geometry} is flat, so it can't be stretched to a size.");
    }
}
