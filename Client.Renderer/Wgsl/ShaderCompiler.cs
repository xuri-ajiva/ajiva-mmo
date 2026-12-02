using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using WgslGenerator;

namespace Client.Wgsl;

/// <param name="GeneratorDiagnostics">What <see cref="WgslShaderGenerator"/> reported about the shader.</param>
/// <param name="Diagnostics">The compiler's diagnostics for the shader and its generated code.</param>
public sealed record ShaderCompileResult(
    bool Success,
    ImmutableArray<Diagnostic> GeneratorDiagnostics,
    ImmutableArray<Diagnostic> Diagnostics,
    TimeSpan GeneratorTime);

/// <summary>
/// Compiles a shader's C# source at runtime the way the build does: runs <see cref="WgslShaderGenerator"/> on it and
/// compiles the shader together with the generated code. Not thread-safe; hot reload compiles one shader at a time.
/// </summary>
public sealed class ShaderCompiler(IEnumerable<SyntaxTree> supportTrees)
{
    private readonly ImmutableArray<SyntaxTree> _supportTrees = [.. supportTrees];
    private readonly CSharpGeneratorDriver _driver = CSharpGeneratorDriver.Create(new WgslShaderGenerator());
    private readonly ImmutableArray<MetadataReference> _references =
        [.. ReferencePaths().Select(path => MetadataReference.CreateFromFile(path))];

    /// <summary>
    /// The assemblies shader code and its generated helpers bind against. Roslyn keeps a full in-memory copy of every
    /// referenced file, so this list stays at what shaders need instead of every loaded assembly.
    /// </summary>
    [RequiresAssemblyFiles("Reads Assembly.Location to reference the shader library")]
    public static IEnumerable<string> ReferencePaths()
    {
        var runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        // Facades the referenced libraries were compiled against; their types forward to System.Private.CoreLib.
        yield return Path.Combine(runtimeDirectory, "System.Runtime.dll");
        yield return Path.Combine(runtimeDirectory, "netstandard.dll");
        yield return typeof(object).Assembly.Location;
        yield return typeof(GlmSharp.glm).Assembly.Location;
        yield return typeof(WebGpuSharp.Device).Assembly.Location;
        yield return typeof(IWgslShader).Assembly.Location;
    }

    /// <param name="path">The shader file; it becomes the generated <see cref="IWgslShader.ShaderSourceFile"/>.</param>
    /// <param name="output">Receives the assembly when compiling succeeds.</param>
    public ShaderCompileResult Compile(string assemblyName, string path, string source, Stream output)
    {
        var shaderTree = CSharpSyntaxTree.ParseText(source, path: path);
        var run = _driver.RunGenerators(CSharpCompilation.Create(assemblyName, [shaderTree], _references));
        var generated = run.GetRunResult();

        // Only the generated class (the last tree). The attribute and I{Shader} interface come from the loaded shader
        // library: renderer code casts to that interface, so the reloaded class has to implement the same type.
#pragma warning disable EPS10 // The optional cryptoPublicKey defaults to a default ImmutableArray, which Roslyn reads as empty.
        var compilation = CSharpCompilation.Create(assemblyName,
            [.. _supportTrees, shaderTree, .. generated.GeneratedTrees.TakeLast(1)], _references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
#pragma warning restore EPS10
        var emit = compilation.Emit(output);

        return new ShaderCompileResult(emit.Success, generated.Diagnostics, emit.Diagnostics,
            run.GetTimingInfo().ElapsedTime);
    }
}
