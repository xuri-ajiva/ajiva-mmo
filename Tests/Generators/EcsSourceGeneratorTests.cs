using System;
using System.Linq;
using Engine.Generators.Core.Ecs;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Tests.Generators;

/// <summary>Only the generator's own output is checked, so the Common types are stubs.</summary>
public class EcsSourceGeneratorTests
{
    private const string Stubs = """
        namespace Engine.Common.Core.Ecs
        {
            public enum ComponentSync : byte { None = 0, Clients = 1, Workers = 2 }
            public enum ComponentStorage : byte { Sparse, Dense, Tag }
            [System.AttributeUsage(System.AttributeTargets.Struct)]
            public sealed class EcsComponentAttribute : System.Attribute
            {
                public ComponentStorage Storage { get; init; }
                public ComponentSync Sync { get; init; }
                public System.Type WireFormat { get; init; }
            }
        }
        """;

    private static (Diagnostic[] Diagnostics, string Generated) Run(string source)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
#pragma warning disable EPS10 // The optional cryptoPublicKey defaults to a default ImmutableArray, which Roslyn reads as empty.
        var compilation = CSharpCompilation.Create("Components",
            [CSharpSyntaxTree.ParseText(Stubs, parse), CSharpSyntaxTree.ParseText(source, parse)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
#pragma warning restore EPS10
        var driver = CSharpGeneratorDriver.Create([new EcsSourceGenerator().AsSourceGenerator()], parseOptions: parse)
            .RunGenerators(compilation, TestContext.Current.CancellationToken);
        var result = driver.GetRunResult();
        return (result.Diagnostics.ToArray(),
            string.Join("\n", result.GeneratedTrees.Select(tree => tree.ToString())).Replace("\r\n", "\n"));
    }

    private static string Component(string name, string body = "public int Value;", string arguments = "") => $$"""
        [Engine.Common.Core.Ecs.EcsComponent({{arguments}})]
        public partial struct {{name}} { {{body}} }
        """;

    [Fact]
    public void The_type_id_is_FNV1a_of_the_full_name()
    {
        var (diagnostics, generated) = Run("namespace Engine.Common.Core.Ecs;\n" + Component("Position"));

        Assert.Empty(diagnostics);
        Assert.Contains("ComponentTypeId ComponentTypeId => new(0xee9bd5adu);", generated);
        Assert.Contains("ComponentTypes.Register<Position>(", generated);
    }

    [Fact]
    public void Attribute_settings_and_the_wire_format_reach_the_registration()
    {
        var (_, generated) = Run("namespace Tests.Generators;\npublic struct Wire;\n" + Component("Moving", arguments:
            "Storage = Engine.Common.Core.Ecs.ComponentStorage.Dense, Sync = Engine.Common.Core.Ecs.ComponentSync.Workers, WireFormat = typeof(Wire)"));

        Assert.Contains("new global::Engine.Common.Core.Ecs.ComponentType<Moving, global::Tests.Generators.Wire>(", generated);
        Assert.Contains("(global::Engine.Common.Core.Ecs.ComponentStorage)1, (global::Engine.Common.Core.Ecs.ComponentSync)2, true", generated);
    }

    [Fact]
    public void Only_components_with_references_register_a_MemoryPack_formatter()
    {
        const string attribute = "namespace MemoryPack { public sealed class MemoryPackableAttribute : System.Attribute; }\n";
        var (diagnostics, withReference) = Run(attribute + "[MemoryPack.MemoryPackable]\n" +
                                               Component("Title", "public string Text;"));
        var (_, unmanaged) = Run(attribute + "[MemoryPack.MemoryPackable]\n" + Component("Number"));

        Assert.Empty(diagnostics);
        Assert.Contains("MemoryPackFormatterProvider.Register<Title>();", withReference);
        Assert.DoesNotContain("MemoryPackFormatterProvider", unmanaged);
    }

    [Fact]
    public void A_struct_without_fields_is_a_tag()
    {
        var (_, generated) = Run("namespace Tests.Generators;\n" + Component("Frozen", ""));

        Assert.Contains("(global::Engine.Common.Core.Ecs.ComponentStorage)2", generated);
    }

    [Fact]
    public void A_local_component_may_hold_references_but_a_synced_one_may_not()
    {
        var (local, generated) = Run("namespace Tests.Generators;\n" + Component("Named", "public string Name;"));
        Assert.Empty(local);
        Assert.Contains("(global::Engine.Common.Core.Ecs.ComponentSync)0, false", generated);

        var (synced, _) = Run("namespace Tests.Generators;\n" + Component("Named", "public string Name;",
            "Sync = Engine.Common.Core.Ecs.ComponentSync.Clients"));
        Assert.Equal("ECS011", Assert.Single(synced).Id);
    }

    [Theory]
    [InlineData("[Engine.Common.Core.Ecs.EcsComponent] public struct Plain { }", "ECS007")]
    [InlineData("public static class Outer { [Engine.Common.Core.Ecs.EcsComponent] public partial struct Inner { } }", "ECS010")]
    [InlineData("[Engine.Common.Core.Ecs.EcsComponent] public partial struct Of<T> { }", "ECS010")]
    public void Declarations_the_generator_cannot_extend_are_errors(string source, string id)
    {
        var (diagnostics, generated) = Run(source);

        Assert.Equal(id, Assert.Single(diagnostics).Id);
        Assert.Empty(generated);
    }

    [Fact]
    public void Two_components_with_the_same_id_are_an_error()
    {
        // Found by search: both names hash to 0x8eaf6827.
        var (diagnostics, _) = Run("namespace Tests.Generators;\n" + Component("C60837") + "\n" + Component("C661500"));

        var duplicate = Assert.Single(diagnostics, d => d.Id == "ECS009");
        Assert.Contains("8eaf6827", duplicate.GetMessage());
    }
}
