using System.Reflection;
using System.Runtime.Loader;
using Engine.Common.Core.Ecs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Engine.Common.Core.Games;

/// <summary>
/// A game's code for one kind of process: its server's or its client's. The engine's programs load the assembly it is in
/// when they start (<see cref="GameModules"/>), and it adds what the game needs to their services.
/// </summary>
/// <remarks>Needs a public constructor without parameters. An assembly has one of them.</remarks>
public interface IGameModule
{
    void AddServices(IServiceCollection services, IConfiguration configuration);
}

public static class GameModules
{
    /// <summary>Names the assembly's file. Without it the program runs without a game.</summary>
    public const string ConfigurationKey = "Game:Module";

    /// <summary>
    /// Loads the game the configuration names and adds its services. What the assembly and the engine both refer to is
    /// the engine's; what only the game needs is taken from the assembly's folder.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is no such file, or not exactly one module in it.</exception>
    public static void AddGameModule(this IHostApplicationBuilder builder)
    {
        if (builder.Configuration[ConfigurationKey] is not { Length: > 0 } configured) return;
        var path = Path.GetFullPath(configured);
        Load(path).AddServices(builder.Services, builder.Configuration);
    }

    /// <summary>
    /// Loads a game's assembly without starting anything, for a tool that must know its components, such as a cook of its
    /// prefabs.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is no such file.</exception>
    public static Assembly LoadAssembly(string path)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) throw new InvalidOperationException($"The game {path} does not exist.");
        var resolver = new AssemblyDependencyResolver(path);
        AssemblyLoadContext.Default.Resolving += (context, name) =>
            resolver.ResolveAssemblyToPath(name) is { } dependency ? context.LoadFromAssemblyPath(dependency) : null;

        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
        // Components arrive by their id, maybe before any code that knows them has run.
        foreach (var reference in assembly.GetReferencedAssemblies())
            if (resolver.ResolveAssemblyToPath(reference) is not null)
                ComponentTypes.RegisterFrom(AssemblyLoadContext.Default.LoadFromAssemblyName(reference));
        ComponentTypes.RegisterFrom(assembly);
        return assembly;
    }

    private static IGameModule Load(string path)
    {
        var assembly = LoadAssembly(path);
        List<TypeInfo> modules = [.. assembly.DefinedTypes.Where(type => type is { IsClass: true, IsAbstract: false } && type.IsAssignableTo(typeof(IGameModule)))];
        if (modules is not [var module])
            throw new InvalidOperationException($"{path} has {modules.Count} classes that implement {nameof(IGameModule)}; it needs one.");
        return (IGameModule)Activator.CreateInstance(module)!;
    }
}
