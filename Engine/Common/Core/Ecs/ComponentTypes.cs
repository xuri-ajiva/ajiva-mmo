using System.Reflection;
using System.Runtime.CompilerServices;

namespace Engine.Common.Core.Ecs;

/// <summary>
/// The component types this process knows. Every assembly with components registers its own when it loads (a generated
/// module initializer), so an assembly loaded later, such as a dungeon's, adds its components to running worlds.
/// </summary>
public static class ComponentTypes
{
    private static readonly Lock Gate = new();
    private static volatile Snapshot _current = new([]);
    private static i32 _nextIndex;

    /// <summary>The registered types right now; a snapshot that later registrations don't change.</summary>
    public static IReadOnlyList<ComponentType> All => _current.All;

    public static ComponentType? Find(ComponentTypeId id) => _current.ById.GetValueOrDefault(id);

    /// <param name="name">The full name, or the struct's name alone where that is unambiguous. Ignores case.</param>
    /// <exception cref="AmbiguousMatchException">Several components have the short name.</exception>
    public static ComponentType? Find(string name)
    {
        if (!_current.ByName.TryGetValue(name, out var type)) return null;
        return type ?? throw new AmbiguousMatchException($"Several components are called {name}; use the full name.");
    }

    /// <exception cref="InvalidOperationException">The assembly that defines the component was unregistered.</exception>
    public static ComponentType<T> Get<T>() where T : struct, IEcsComponent<T> => ComponentType<T>.Registered ??
        throw new InvalidOperationException($"{typeof(T)} is not registered (any more).");

    /// <summary>
    /// Registers the components of <paramref name="assembly"/> now instead of when its code first runs. Call it after
    /// loading an assembly that is only known by its data.
    /// </summary>
    public static void RegisterFrom(Assembly assembly) =>
        RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);

    /// <summary>Called by generated module initializers.</summary>
    /// <exception cref="InvalidOperationException">
    /// A type's id is taken: two names have the same hash, or an older load of the assembly is still registered.
    /// </exception>
    public static void Register<T>(ComponentType<T> type) where T : struct, IEcsComponent<T>
    {
        lock (Gate)
        {
            if (_current.ById.TryGetValue(type.Id, out var other))
                throw new InvalidOperationException(other.Name == type.Name
                    ? $"{type.Name} is already registered from {other.ClrType.Assembly}; unregister that first."
                    : $"{type.Name} and {other.Name} have the same type id {type.Id}; rename one of them.");
            type.Index = _nextIndex++;
            ComponentType<T>.Registered = type;
            _current = new Snapshot([.. _current.All, type]);
        }
    }

    /// <summary>
    /// Forgets the components of <paramref name="assembly"/> so it can be unloaded or replaced. The caller must already
    /// have dropped their stores from every world (<see cref="EcsWorld.DropStore"/>).
    /// </summary>
    /// <returns>The types that were removed.</returns>
    public static IReadOnlyList<ComponentType> Unregister(Assembly assembly)
    {
        lock (Gate)
        {
            var removed = _current.All.Where(type => type.ClrType.Assembly == assembly).ToArray();
            foreach (var type in removed) type.OnUnregistered();
            _current = new Snapshot([.. _current.All.Except(removed)]);
            return removed;
        }
    }

    private sealed class Snapshot
    {
        public readonly ComponentType[] All;
        public readonly Dictionary<ComponentTypeId, ComponentType> ById;

        /// <summary>Null for a short name that several types have.</summary>
        public readonly Dictionary<string, ComponentType?> ByName = new(StringComparer.OrdinalIgnoreCase);

        public Snapshot(ComponentType[] all)
        {
            All = all;
            ById = all.ToDictionary(type => type.Id);
            foreach (var type in all)
            {
                ByName[type.Name] = type;
                var shortName = type.Name[(type.Name.LastIndexOf('.') + 1)..];
                if (shortName != type.Name) ByName[shortName] = ByName.ContainsKey(shortName) ? null : type;
            }
        }
    }
}
