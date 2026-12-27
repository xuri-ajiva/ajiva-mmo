using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Engine.Generators.Core.Network;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Engine.Generators.Core.Ecs;

/// <summary>
/// Gives every struct with <c>[EcsComponent]</c> its type id and registers it in <c>Engine.Common.Core.Ecs.ComponentTypes</c>
/// through a module initializer. Stores, worlds and serialization are library code in <c>Engine.Common.Core.Ecs</c>.
/// </summary>
[Generator]
public class EcsSourceGenerator : IIncrementalGenerator
{
    private const string AttributeName = "Engine.Common.Core.Ecs.EcsComponentAttribute";
    private const string Ecs = "global::Engine.Common.Core.Ecs";

    // Values of the enums in Engine.Common.Core.Ecs; the generator can't reference them.
    private const int SharedScope = 3;
    private const int TagStorage = 2;

    private sealed record ComponentModel(string Namespace, string Name, string FullName, uint Id, int Scope,
        int Storage, int Sync, string? WireFormat, bool IsUnmanaged, bool Serializable,
        LocationInfo? Location,
        EquatableArray<DiagnosticInfo> Diagnostics);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var components = context.SyntaxProvider.ForAttributeWithMetadataName(AttributeName,
            static (node, _) => node is TypeDeclarationSyntax,
            static (ctx, _) => BuildModel(ctx));

        context.RegisterSourceOutput(components, static (ctx, model) =>
        {
            foreach (var diagnostic in model.Diagnostics) ctx.ReportDiagnostic(diagnostic.ToDiagnostic());
            if (!model.Diagnostics.Any())
                ctx.AddSource($"{model.FullName}.Component.g.cs", SourceText.From(Source(model), Encoding.UTF8));
        });
        context.RegisterSourceOutput(components.Collect(), static (ctx, models) => ReportDuplicates(ctx, models));
    }

    private static ComponentModel BuildModel(GeneratorAttributeSyntaxContext context)
    {
        var symbol = (INamedTypeSymbol)context.TargetSymbol;
        var syntax = (TypeDeclarationSyntax)context.TargetNode;
        var arguments = context.Attributes[0].NamedArguments.ToDictionary(pair => pair.Key, pair => pair.Value.Value);
        int Enum(string name, int fallback) =>
            arguments.TryGetValue(name, out var value) && value is byte number ? number : fallback;

        var isTag = !symbol.GetMembers().OfType<IFieldSymbol>().Any(field => !field.IsStatic);
        var serializable = symbol.IsUnmanagedType || symbol.GetAttributes()
            .Any(attribute => attribute.AttributeClass?.ToDisplayString() == "MemoryPack.MemoryPackableAttribute");
        var sync = Enum("Sync", 0);

        var location = syntax.Identifier.GetLocation();
        var diagnostics = new List<DiagnosticInfo>();
        if (!syntax.Modifiers.Any(SyntaxKind.PartialKeyword))
            diagnostics.Add(DiagnosticInfo.Create(EcsGeneratorRules.MustBePartialRule, location, symbol.Name));
        if (symbol.ContainingType is not null || symbol.IsGenericType)
            diagnostics.Add(DiagnosticInfo.Create(EcsGeneratorRules.MustBeTopLevelRule, location, symbol.Name));
        if (sync != 0 && !serializable)
            diagnostics.Add(DiagnosticInfo.Create(EcsGeneratorRules.NotSerializableRule, location, symbol.Name));

        var fullName = symbol.ToDisplayString();
        return new ComponentModel(
            symbol.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : "",
            symbol.Name, fullName, TypeId(fullName),
            Enum("Scope", SharedScope), isTag ? TagStorage : Enum("Storage", 0), sync,
            (arguments.TryGetValue("WireFormat", out var wire) ? wire as ITypeSymbol : null)
                ?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            symbol.IsUnmanagedType, serializable, LocationInfo.From(location), diagnostics.ToEquatableArray());
    }

    private static void ReportDuplicates(SourceProductionContext context, ImmutableArray<ComponentModel> models)
    {
        var byId = new Dictionary<uint, ComponentModel>();
        foreach (var model in models)
        {
            if (!byId.TryGetValue(model.Id, out var other)) byId.Add(model.Id, model);
            else if (other.FullName != model.FullName)
                context.ReportDiagnostic(Diagnostic.Create(EcsGeneratorRules.DuplicateTypeIdRule,
                    model.Location?.ToLocation(), other.FullName, model.FullName, model.Id.ToString("x8")));
        }
    }

    /// <summary>FNV-1a (32 bit) of the UTF-8 full name, as <c>Engine.Common.Core.Ecs.ComponentTypeId</c> documents.</summary>
    private static uint TypeId(string fullName)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(fullName))
        {
            hash ^= b;
            hash *= 16777619u;
        }

        return hash;
    }

    private static string Source(ComponentModel model)
    {
        var typeArguments = model.WireFormat is null ? model.Name : $"{model.Name}, {model.WireFormat}";
        // Otherwise MemoryPack finds the formatter by reflection, which trimming can break.
        var formatter = model is { Serializable: true, IsUnmanaged: false }
            ? $"\n        global::MemoryPack.MemoryPackFormatterProvider.Register<{model.Name}>();"
            : "";
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        if (model.Namespace.Length > 0) sb.AppendLine($"namespace {model.Namespace};").AppendLine();
        sb.AppendLine($$"""
            partial struct {{model.Name}} : {{Ecs}}.IEcsComponent<{{model.Name}}>
            {
                public static {{Ecs}}.ComponentTypeId ComponentTypeId => new(0x{{model.Id:x8}}u);
            }

            [global::System.Runtime.CompilerServices.CompilerGenerated]
            file static class ComponentRegistration
            {
                [global::System.Runtime.CompilerServices.ModuleInitializer]
                internal static void Register()
                {{{formatter}}
                    {{Ecs}}.ComponentTypes.Register<{{model.Name}}>(
                        new {{Ecs}}.ComponentType<{{typeArguments}}>(({{Ecs}}.ComponentScope){{model.Scope}},
                            ({{Ecs}}.ComponentStorage){{model.Storage}}, ({{Ecs}}.ComponentSync){{model.Sync}}, {{(model.Serializable ? "true" : "false")}}));
                }
            }
            """);
        return sb.ToString();
    }
}
