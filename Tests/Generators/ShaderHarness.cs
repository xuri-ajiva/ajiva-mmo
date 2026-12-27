using Engine.Generators.Wgsl;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Tests.Generators;

/// <summary>
/// Runs <see cref="WgslShaderGenerator"/> over shader sources the way a consuming project would: with the renderer's
/// BuiltIn shader library, the global numeric aliases, GlmSharp, WebGPUSharp and a chosen <c>WgslGeneratorApi</c>.
/// </summary>
internal static class ShaderHarness
{
    public static string RepositoryRoot { get; } = FindRepositoryRoot();
    public static string ShaderDirectory => Path.Combine(RepositoryRoot, "Engine", "Client", "Renderer", "Wgsl");

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    internal static readonly Lazy<ImmutableArray<SyntaxTree>> SupportTrees = new(() =>
    [
        .. new[] { "BuiltIn.cs", "BuiltIn.g.cs", "IWgslShader.cs" }
            .Select(file => Parse(File.ReadAllText(Path.Combine(ShaderDirectory, file)))),
        Parse(File.ReadAllText(Path.Combine(RepositoryRoot, "Engine", "GlobalUsings.cs"))),
    ]);

    /// <summary>The renderer's shared shader files, by the names of the types each declares.</summary>
    private static readonly Lazy<Dictionary<string, string>> SharedSources = new(() =>
        Directory.GetFiles(ShaderDirectory, "*.wgsl.cs").Select(File.ReadAllText)
            .Where(source => source.Contains("[GenerateWgsl"))
            .SelectMany(source => Regex.Matches(source, @"\bpartial (?:struct|class) (\w+)")
                .Select(match => (Type: match.Groups[1].Value, Source: source)))
            .ToDictionary(shared => shared.Type, shared => shared.Source));

    private static readonly Lazy<ImmutableArray<MetadataReference>> References = new(() =>
    {
        // Touch the libraries generated code refers to so they are loaded, then reference everything loaded.
        Type[] anchors =
        [
            typeof(object), typeof(GlmSharp.glm), typeof(System.Numerics.Vector3), typeof(DynamicAttribute),
            typeof(WebGpuSharp.Device),
        ];
        return
        [
            .. anchors.Select(type => type.Assembly)
                .Concat(AppDomain.CurrentDomain.GetAssemblies())
                .Where(assembly => !assembly.IsDynamic && !string.IsNullOrWhiteSpace(assembly.Location))
                .Select(assembly => assembly.Location)
                .Distinct()
                .Select(location => (MetadataReference)MetadataReference.CreateFromFile(location)),
        ];
    });

    public static SyntaxTree Parse(string source) => CSharpSyntaxTree.ParseText(source, ParseOptions);

    public static string ReadShader(string fileName) => File.ReadAllText(Path.Combine(ShaderDirectory, fileName));

    /// <summary>Runs one of the renderer's shaders, or an edited copy, together with the shared files it imports.</summary>
    public static GeneratorRun RunRendererShader(string? api, string shaderSource, params string[] otherSources)
    {
        var imported = Regex.Matches(shaderSource, @"\[WgslImport\(typeof\((\w+)\)\)\]")
            .Select(match => SharedSources.Value[match.Groups[1].Value]).Distinct();
        return Run(api, [shaderSource, .. imported, .. otherSources]);
    }

    /// <param name="api">The <c>WgslGeneratorApi</c> value, or null to leave the property unset.</param>
    public static GeneratorRun Run(string? api, params string[] shaderSources)
    {
#pragma warning disable EPS10 // The optional cryptoPublicKey defaults to a default ImmutableArray, which Roslyn reads as empty.
        var input = CSharpCompilation.Create($"Shaders_{Guid.NewGuid():N}",
            [.. SupportTrees.Value, .. shaderSources.Select(Parse)],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true,
                nullableContextOptions: NullableContextOptions.Enable));
#pragma warning restore EPS10

        var globalOptions = new Dictionary<string, string>();
        if (api is not null) globalOptions["build_property.WgslGeneratorApi"] = api;

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new WgslShaderGenerator().AsSourceGenerator()],
            parseOptions: ParseOptions,
            optionsProvider: new GlobalOptionsProvider(globalOptions));
        driver = driver.RunGeneratorsAndUpdateCompilation(input, out var output, out _);
        var result = driver.GetRunResult();
        return new GeneratorRun(result.Diagnostics, result.GeneratedTrees, (CSharpCompilation)output);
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

    private sealed class GlobalOptionsProvider(Dictionary<string, string> global) : AnalyzerConfigOptionsProvider
    {
        private static readonly DictionaryOptions Empty = new([]);
        public override AnalyzerConfigOptions GlobalOptions { get; } = new DictionaryOptions(global);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => Empty;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => Empty;
    }

    private sealed class DictionaryOptions(Dictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
    }
}

internal sealed record GeneratorRun(
    ImmutableArray<Diagnostic> GeneratorDiagnostics,
    ImmutableArray<SyntaxTree> GeneratedTrees,
    CSharpCompilation Compilation)
{
    /// <summary>Errors in the shader and its generated code. Checking the big support files each time would take longer.</summary>
    public IEnumerable<Diagnostic> CompileErrors => field ??=
    [
        .. Compilation.SyntaxTrees.Except(ShaderHarness.SupportTrees.Value)
            .SelectMany(tree => Compilation.GetSemanticModel(tree).GetDiagnostics())
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
    ];

    public IEnumerable<Diagnostic> GeneratorErrors =>
        GeneratorDiagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

    public string Generated(string fileName) =>
        GeneratedTrees.Single(tree => Path.GetFileName(tree.FilePath) == fileName).ToString();

    public void AssertClean()
    {
        Assert.True(!GeneratorErrors.Any(), string.Join(Environment.NewLine, GeneratorErrors));
        Assert.True(!CompileErrors.Any(), string.Join(Environment.NewLine, CompileErrors.Take(20)));
    }

    public Assembly Load()
    {
        AssertClean();
        using var stream = new MemoryStream();
        var emit = Compilation.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        return Assembly.Load(stream.ToArray());
    }
}
