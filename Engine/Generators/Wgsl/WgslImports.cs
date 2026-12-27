using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Engine.Generators.Wgsl;

/// <summary>
/// Metadata about one <c>[GenerateWgsl]</c> struct or helper class, built either from a syntax declaration in the
/// current compilation or from compiled assembly metadata (for single-file hot reload).
/// </summary>
internal sealed class WgslImportInfo
{
    public const string GenerateWgslAttribute = "Engine.Generators.GenerateWgslAttribute";
    public const string VertexInputAttribute = "Engine.Generators.VertexInputAttribute";
    public const string WgslImportAttribute = "Engine.Generators.WgslImportAttribute";
    public const string WgslRequiresAttribute = "Engine.Generators.WgslRequiresAttribute";
    public const string WgslVertexFieldAttribute = "Engine.Generators.WgslVertexFieldAttribute";
    public const string WgslUnfilterableParamAttribute = "Engine.Generators.WgslUnfilterableParamAttribute";

    public const string WgslSourceField = "WgslSource";
    public const string WgslLineCountField = "WgslLineCount";
    public const string WgslInterfaceHashField = "WgslInterfaceHash";
    public const string WgslSourceFileField = "WgslSourceFile";

    public required string Name { get; init; }
    public required string QualifiedName { get; init; }
    public required bool IsStruct { get; init; }
    public required bool IsVertexInput { get; init; }
    public required bool IsRuntimeSized { get; init; }
    public required int LineCount { get; init; }
    public required ulong InterfaceHash { get; init; }
    public required string SourceFile { get; init; }
    public required IReadOnlyList<string> Methods { get; init; }
    public required IReadOnlyList<VertexAttributeInfo> VertexAttributes { get; init; }
    public required IReadOnlyList<string> RequiredStructQualifiedNames { get; init; }
    public required IReadOnlyList<string> RequiredStructNames { get; init; }
    public IReadOnlyList<(string Method, int ParameterIndex)> UnfilterableTextureParams { get; init; } = [];

    public static bool HasAttribute(ISymbol symbol, string fullMetadataName) =>
        symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == fullMetadataName);

    public static string FullName(INamedTypeSymbol symbol) =>
        symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    /// <summary>Reads a <c>[GenerateWgsl]</c> type that was already compiled into a referenced assembly.</summary>
    public static WgslImportInfo? FromMetadata(INamedTypeSymbol symbol)
    {
        if (!HasAttribute(symbol, GenerateWgslAttribute)) return null;

        var isStruct = symbol.TypeKind == TypeKind.Struct;
        var isVertexInput = isStruct && HasAttribute(symbol, VertexInputAttribute);
        var qualifiedName = FullName(symbol);

        var lineCount = ReadConst<int>(symbol, WgslLineCountField);
        var interfaceHash = ReadConst<ulong>(symbol, WgslInterfaceHashField);
        var sourceFile = ReadConst<string>(symbol, WgslSourceFileField) ?? string.Empty;

        var fields = symbol.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && !f.IsImplicitlyDeclared).ToList();
        var isRuntimeSized = isStruct && fields.LastOrDefault()?.Type is IArrayTypeSymbol;

        var methods = isStruct
            ? []
            : symbol.GetMembers().OfType<IMethodSymbol>()
                .Where(m => m.MethodKind == MethodKind.Ordinary && m.IsStatic)
                .Select(m => m.Name)
                .Distinct()
                .ToArray();

        var vertexAttributes = new List<VertexAttributeInfo>();
        if (isVertexInput)
        {
            foreach (var attr in symbol.GetAttributes())
            {
                if (attr.AttributeClass?.ToDisplayString() != WgslVertexFieldAttribute) continue;
                if (attr.ConstructorArguments.Length < 4) continue;
                var location = (uint)attr.ConstructorArguments[0].Value!;
                var fieldName = (string)attr.ConstructorArguments[1].Value!;
                var formatName = (string)attr.ConstructorArguments[2].Value!;
                var isPacked = (bool)attr.ConstructorArguments[3].Value!;
                vertexAttributes.Add(new VertexAttributeInfo
                {
                    Location = location,
                    Name = fieldName,
                    FormatName = formatName,
                    StructName = symbol.Name,
                    LayoutTypeName = isPacked ? $"{qualifiedName}.{PackedVertexStruct.Name}" : qualifiedName,
                });
            }
        }

        var requiredQualified = new List<string>();
        var requiredNames = new List<string>();
        var unfilterableParams = new List<(string Method, int ParameterIndex)>();
        foreach (var attr in symbol.GetAttributes())
        {
            var attrName = attr.AttributeClass?.ToDisplayString();
            if (attrName == WgslRequiresAttribute &&
                attr.ConstructorArguments.Length == 1 &&
                attr.ConstructorArguments[0].Value is INamedTypeSymbol required)
            {
                requiredQualified.Add(FullName(required));
                requiredNames.Add(required.Name);
            }
            else if (attrName == WgslUnfilterableParamAttribute &&
                     attr.ConstructorArguments.Length == 2 &&
                     attr.ConstructorArguments[0].Value is string methodName &&
                     attr.ConstructorArguments[1].Value is int paramIndex)
            {
                unfilterableParams.Add((methodName, paramIndex));
            }
        }

        return new WgslImportInfo
        {
            Name = symbol.Name,
            QualifiedName = qualifiedName,
            IsStruct = isStruct,
            IsVertexInput = isVertexInput,
            IsRuntimeSized = isRuntimeSized,
            LineCount = lineCount,
            InterfaceHash = interfaceHash,
            SourceFile = sourceFile,
            Methods = methods,
            VertexAttributes = vertexAttributes,
            RequiredStructQualifiedNames = requiredQualified,
            RequiredStructNames = requiredNames,
            UnfilterableTextureParams = unfilterableParams,
        };
    }

    private static T? ReadConst<T>(INamedTypeSymbol symbol, string fieldName)
    {
        var field = symbol.GetMembers(fieldName).OfType<IFieldSymbol>().FirstOrDefault(f => f.HasConstantValue);
        return field?.ConstantValue is T value ? value : default;
    }
}
