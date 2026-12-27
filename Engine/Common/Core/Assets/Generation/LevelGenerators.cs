using System.Reflection;
using System.Runtime.CompilerServices;

namespace Engine.Common.Core.Assets.Generation;

/// <summary>
/// The generators this process knows, by the names level sources use. An assembly with generators of its own, such as a
/// game's, registers them in a module initializer.
/// </summary>
public static class LevelGenerators
{
    private static readonly Lock Gate = new();

    private static volatile Dictionary<string, LevelGenerator> _known =
        new LevelGenerator[] { new ForestGenerator(), new RoomsGenerator(), new FloorGenerator(), new RoadsideGenerator() }
            .ToDictionary(generator => generator.Name, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyCollection<LevelGenerator> All => _known.Values;

    public static LevelGenerator? Find(string name) => _known.GetValueOrDefault(name);

    /// <exception cref="InvalidDataException">There is none; the assembly that has it may be missing.</exception>
    public static LevelGenerator Get(string name) => Find(name) ?? throw new InvalidDataException(
        $"There is no level generator '{name}' here, only {string.Join(", ", _known.Keys.Order(StringComparer.Ordinal))}.");

    /// <summary>Registers what <paramref name="assembly"/> has now instead of when its code first runs.</summary>
    public static void RegisterFrom(Assembly assembly) =>
        RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);

    /// <exception cref="InvalidOperationException">Another one has the name.</exception>
    public static void Register(LevelGenerator generator)
    {
        lock (Gate)
        {
            var known = new Dictionary<string, LevelGenerator>(_known, StringComparer.OrdinalIgnoreCase);
            if (!known.TryAdd(generator.Name, generator))
                throw new InvalidOperationException($"{generator.GetType()} and {known[generator.Name].GetType()} are both called '{generator.Name}'.");
            _known = known;
        }
    }

    /// <summary>Forgets the generators of <paramref name="assembly"/>, so that it can be unloaded or replaced.</summary>
    public static void Unregister(Assembly assembly)
    {
        lock (Gate)
            _known = _known.Where(pair => pair.Value.GetType().Assembly != assembly)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    }
}
