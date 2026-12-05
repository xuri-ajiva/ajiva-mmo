using System;
using System.Linq;
using AjivaGenerator.Ecs;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace WgslGenerator.Tests;

/// <summary>
/// Component type ids and the component table. Only the generator's own output is checked, so the Common types
/// are stubs.
/// </summary>
public class ComponentTableGeneratorTests
{
    private const string Stubs = """
        namespace Common.Ecs
        {
            public interface IComponent;
        }
        """;

    private static (Diagnostic[] Diagnostics, string Generated) Run(string source)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create("Components",
            [CSharpSyntaxTree.ParseText(Stubs, parse), CSharpSyntaxTree.ParseText(source, parse)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = CSharpGeneratorDriver.Create([new EcsSourceGenerator().AsSourceGenerator()], parseOptions: parse)
            .RunGenerators(compilation, TestContext.Current.CancellationToken);
        var result = driver.GetRunResult();
        return (result.Diagnostics.ToArray(),
            string.Join(Environment.NewLine, result.GeneratedTrees.Select(tree => tree.ToString())));
    }

    private static string Component(string name, string body = "public int Value;") => $$"""
        [Ajiva.Ecs.EcsComponent(Ajiva.Ecs.ComponentScope.Shared, Ajiva.Ecs.ComponentSync.None, Ajiva.Ecs.ComponentFlags.Dense)]
        public partial struct {{name}} : Common.Ecs.IComponent { {{body}} }
        """;

    [Fact]
    public void The_type_id_is_FNV1a_of_the_full_name()
    {
        var (diagnostics, generated) = Run("namespace Common.Ecs;\n" + Component("Position"));

        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("ComponentTypeId ComponentTypeId => new(0x11926750u);", generated);
        Assert.Contains("new(new(0x11926750u), \"Common.Ecs.Position\"", generated);
    }

    [Fact]
    public void A_component_holding_references_gets_no_serializer()
    {
        var (_, generated) = Run("namespace Tests;\n" + Component("Named", "public string Name;"));

        Assert.Contains("typeof(global::Tests.Named), true, true,\n            null, null)",
            generated.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Two_components_with_the_same_id_are_an_error()
    {
        // Found by search: both names hash to 0x7a72dfc3.
        var (diagnostics, _) = Run("namespace Tests;\n" + Component("C56937") + "\n" + Component("C283430"));

        var duplicate = Assert.Single(diagnostics, d => d.Id == "ECS009");
        Assert.Contains("7a72dfc3", duplicate.GetMessage());
    }
}
