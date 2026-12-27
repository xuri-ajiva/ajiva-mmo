namespace Engine.Common.Core.Assets.Generation;

/// <summary>
/// Something a level can set for a <see cref="LevelGenerator"/>. The cook reads and checks the level's
/// <c>parameters</c> by these, and the editor shows an input for each, so a generator that gets another field needs
/// nothing else.
/// </summary>
/// <param name="name">As the level source spells it.</param>
/// <param name="description">For the editor.</param>
public abstract class GeneratorField(string name, string description)
{
    public string Name => name;
    public string Description => description;
}

/// <param name="whole">Only whole numbers make sense.</param>
public sealed class NumberField(string name, f32 initial, f32 min, f32 max, string description, bool whole = false)
    : GeneratorField(name, description)
{
    public f32 Initial => initial;
    public f32 Min => min;
    public f32 Max => max;
    public bool IsWhole => whole;
}

public sealed class FlagField(string name, bool initial, string description) : GeneratorField(name, description)
{
    public bool Initial => initial;
}

public enum GeneratorSlotKind : u8
{
    /// <summary>A mesh or a prefab that becomes fixed geometry (<see cref="GeneratedLevel.Place"/>).</summary>
    Geometry,

    /// <summary>A prefab that a server makes entities of (<see cref="GeneratedLevel.Spawn"/>).</summary>
    Entities,

    Material,
}

/// <param name="many">Takes any number of assets, for the generator to pick from.</param>
/// <param name="optional">Can stay empty.</param>
public sealed class SlotField(string name, GeneratorSlotKind kind, string description, bool many = false, bool optional = false)
    : GeneratorField(name, description)
{
    public GeneratorSlotKind Kind => kind;
    public bool IsMany => many;
    public bool IsOptional => optional;
}
