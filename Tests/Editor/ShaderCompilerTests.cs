using System.Runtime.Loader;
using Engine.Editor.Shaders;
using Engine.Client.Renderer.Wgsl;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Tests.Editor;

/// <summary>Compiles every renderer shader file the way hot reload does, with its reduced reference set.</summary>
public sealed class ShaderCompilerTests
{
    internal static readonly string RepositoryRoot = FindRepositoryRoot();
    private static readonly string ShaderDirectory = Path.Combine(RepositoryRoot, "Engine", "Client", "Renderer", "Wgsl");

    // Shared like in the editor, so the references are only read once; the cases of one class don't run in parallel.
    private static readonly ShaderCompiler Compiler = new([
        CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(RepositoryRoot, "Engine", "GlobalUsings.cs")))
    ]);

    /// <summary>Without the shared files that shaders import; they compile as part of those.</summary>
    public static TheoryData<string> ShaderFiles() =>
    [
        .. Directory.GetFiles(ShaderDirectory, "*.wgsl.cs").Where(path => File.ReadAllText(path).Contains("[GenerateShader]"))
            .Select(Path.GetFileName).OfType<string>()
    ];

    [Theory]
    [MemberData(nameof(ShaderFiles))]
    public void ShaderFile_CompilesAndLoadsLikeHotReload(string fileName)
    {
        var path = Path.Combine(ShaderDirectory, fileName);
        using var assembly = new MemoryStream();

        var result = Compiler.Compile("Reload_" + fileName.Replace('.', '_'), path,
            File.ReadAllText(path), assembly);

        Assert.True(result.Success, string.Join(Environment.NewLine,
            result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Take(10)));

        var context = new AssemblyLoadContext(fileName, isCollectible: true);
        try
        {
            assembly.Position = 0;
            var type = context.LoadFromStream(assembly).DefinedTypes.Single(t => typeof(IWgslShader).IsAssignableFrom(t));
            var shader = (IWgslShader)Activator.CreateInstance(type)!;
            Assert.Equal(path, shader.ShaderSourceFile);
            // Renderer code casts reloaded shaders to the library's I{Shader} interface.
            var libraryInterface = typeof(IWgslShader).Assembly.GetType($"{type.Namespace}.I{type.Name}");
            Assert.NotNull(libraryInterface);
            Assert.True(libraryInterface.IsInstanceOfType(shader));
            // Clients compare it with their own build's hash before taking WGSL the editor published.
            var built = new CompiledShaderManager().Shaders.SingleOrDefault(s => s.GetType().Name == type.Name);
            if (built is not null) Assert.Equal(built.InterfaceHash, shader.InterfaceHash);
        }
        finally
        {
            context.Unload();
        }
    }

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ajiva-mmo.slnx")))
                return dir.FullName;
        }

        throw new DirectoryNotFoundException("Could not find ajiva-mmo.slnx above " + AppContext.BaseDirectory);
    }
}
