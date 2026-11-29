using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace WgslGenerator.Tests;

public class SourceGeneratorWithAttributesTests
{
    private readonly ITestOutputHelper _testOutputHelper;

    public SourceGeneratorWithAttributesTests(ITestOutputHelper testOutputHelper)
    {
        _testOutputHelper = testOutputHelper;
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

    [Fact]
    public void GenerateReportMethod()
    {
        // Create an instance of the source generator.
        var generator = new WgslShaderGenerator();

        // Source generators should be tested using 'GeneratorDriver'.
        var driver = CSharpGeneratorDriver.Create(generator);

        var repositoryRoot = FindRepositoryRoot();
        var basePath = Path.Combine(repositoryRoot, "Client.Renderer", "Wgsl");
        // We need to create a compilation with the required source code.
        var compilation = CSharpCompilation.Create(nameof(SourceGeneratorWithAttributesTests),
            [
                CSharpSyntaxTree.ParseText(File.ReadAllText($"{basePath}/DeferredShader.wgsl.cs")),
                //CSharpSyntaxTree.ParseText(File.ReadAllText($"{basePath}/TempleShader.wgsl.cs")),
                //CSharpSyntaxTree.ParseText(File.ReadAllText($"{basePath}/PbrDeferredLightingShader.wgsl.cs")),
                //CSharpSyntaxTree.ParseText(File.ReadAllText($"{basePath}/ObjectSamplingShader.wgsl.cs")),
            ],
            [
                // To support 'System.Attribute' inheritance, add reference to 'System.Private.CoreLib'.
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            ]);
        var start = Stopwatch.GetTimestamp();

        // Run generators and retrieve all results.
        GeneratorDriverRunResult result = driver.RunGenerators(compilation).GetRunResult();

        var end = Stopwatch.GetTimestamp();
        _testOutputHelper.WriteLine($"Generator: {TimeSpan.FromTicks(end - start)}");

        List<SyntaxTree> syntaxTrees =
        [
            CSharpSyntaxTree.ParseText(File.ReadAllText($"{basePath}/DeferredShader.wgsl.cs")),
            CSharpSyntaxTree.ParseText(File.ReadAllText($"{basePath}/BuiltIn.cs")),
            CSharpSyntaxTree.ParseText(File.ReadAllText($"{basePath}/BuiltIn.g.cs")),
            CSharpSyntaxTree.ParseText(File.ReadAllText($"{basePath}/IWgslShader.cs")),
            CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(repositoryRoot, "Common", "GlobalUsings.cs"))),
        ];
        syntaxTrees.AddRange(result.GeneratedTrees);

        //get all MetadataReference for current process
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrWhiteSpace(a.Location))
            .Select(a => MetadataReference.CreateFromFile(a.Location))
            .ToList();


        List<MetadataReference> metadataReferences =
        [
            compilation.ToMetadataReference(),
            MetadataReference.CreateFromFile(typeof(ValueTuple).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(GlmSharp.glm).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Numerics.Vector3).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Silk.NET.WebGPU.Adapter).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Silk.NET.WebGPU.Safe.AdapterInfo).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Silk.NET.Core.RawImage).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(DynamicAttribute).Assembly
                .Location),
        ];

        metadataReferences.AddRange(references);

        var next = CSharpCompilation.Create(nameof(SourceGeneratorWithAttributesTests),
            syntaxTrees, metadataReferences, new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary, true, allowUnsafe: true));


        MemoryStream str = new();
        start = Stopwatch.GetTimestamp();
        var emit = next.Emit(str);
        end = Stopwatch.GetTimestamp();
        _testOutputHelper.WriteLine($"Emit: {TimeSpan.FromTicks(end - start)}");

        if (emit.Success)
        {
            start = Stopwatch.GetTimestamp();
            // load assembly
            var assembly = System.Reflection.Assembly.Load(str.ToArray());
            // get type
            var type = assembly.GetType("Client.Wgsl.DeferredShader");
            Assert.NotNull(type);
            var shader = Activator.CreateInstance(type);
            var shaderCode = type.GetProperty("ShaderSource")?.GetValue(shader) as string;
            _testOutputHelper.WriteLine(shaderCode ?? "<no shader source>");
            end = Stopwatch.GetTimestamp();
            _testOutputHelper.WriteLine($"Assembly: {TimeSpan.FromTicks(end - start)}");
            Assert.NotNull(shaderCode);
        }
        else
        {
            var errors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error);
            Assert.Fail("Emit failed:" + Environment.NewLine + string.Join(Environment.NewLine, errors));
        }
    }
}
