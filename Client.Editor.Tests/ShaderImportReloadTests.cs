using System.Runtime.Loader;
using Client.Editor.Shaders;
using Client.Renderer.Tests;
using Client.Wgsl;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Client.Editor.Tests;

public sealed class ShaderImportReloadTests
{
    private static readonly string RepositoryRoot = FindRepositoryRoot();
    private static readonly string ShaderDirectory = Path.Combine(RepositoryRoot, "Client.Renderer", "Wgsl");

    private static readonly ShaderCompiler Compiler = new([
        CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(RepositoryRoot, "Common", "GlobalUsings.cs")))
    ]);

    [Fact]
    public void Fog_shaders_report_their_direct_import_files()
    {
        IWgslShader shader = new FogIntegrateShader();
        var names = shader.ShaderImportFiles.Select(Path.GetFileName).ToArray();
        Assert.Contains("FogUniforms.wgsl.cs", names);
        Assert.Contains("FogCommon.wgsl.cs", names);
    }

    [Fact]
    public async Task Editing_imported_helper_recompiles_dependent_shader_with_same_InterfaceHash()
    {
        var shaderPath = Path.Combine(ShaderDirectory, "FogIntegrateShader.wgsl.cs");
        var commonPath = Path.Combine(ShaderDirectory, "FogCommon.wgsl.cs");
        var editedCommon = File.ReadAllText(commonPath).Replace("const f32 growth = 5.0f;", "const f32 growth = 4.0f;");
        var importedTree = CSharpSyntaxTree.ParseText(editedCommon, path: commonPath,
            cancellationToken: TestContext.Current.CancellationToken);

        using var assembly = new MemoryStream();
        var result = Compiler.Compile("Reload_FogIntegrate_EditedCommon", shaderPath,
            File.ReadAllText(shaderPath), assembly, [importedTree]);

        Assert.True(result.Success, string.Join(Environment.NewLine,
            result.GeneratorDiagnostics.Concat(result.Diagnostics)
                .Where(d => d.Severity == DiagnosticSeverity.Error)));

        var context = new AssemblyLoadContext(nameof(Editing_imported_helper_recompiles_dependent_shader_with_same_InterfaceHash),
            isCollectible: true);
        try
        {
            assembly.Position = 0;
            var type = context.LoadFromStream(assembly).DefinedTypes.Single(t => typeof(IWgslShader).IsAssignableFrom(t));
            var reloaded = (IWgslShader)Activator.CreateInstance(type)!;
            var built = new FogIntegrateShader();

            Assert.IsAssignableFrom<IFogIntegrateShader>(reloaded);
            Assert.Equal(built.InterfaceHash, reloaded.InterfaceHash);
            Assert.Contains("let growth = 4.0f;", reloaded.ShaderSource);
            Assert.DoesNotContain("let growth = 5.0f;", reloaded.ShaderSource);

            await using var gpu = await TestGpu.StartAsync();
            var validation = await new ShaderValidator(gpu.Device).ValidateAsync(reloaded, TestContext.Current.CancellationToken);
            Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Describe()));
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
