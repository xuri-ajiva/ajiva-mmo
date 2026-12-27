using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Engine.Generators.Wgsl;

/// <summary>
/// Checks that C# structs bound to WGSL uniform or storage buffers have the same field offsets and sizes as WGSL
/// expects. WGSL aligns 2-component vectors to 8 bytes and 3-/4-component vectors and matrices to 16 bytes, while C#
/// packs scalar-backed structs to 4 bytes, so missing padding silently shifts every subsequent field.
/// </summary>
internal static class BufferLayoutChecker
{
    private readonly struct LayoutInfo(int csharpSize, int wgslSize, int wgslAlign, bool hasRuntimeArray = false)
    {
        public int CSharpSize { get; } = csharpSize;
        public int WgslSize { get; } = wgslSize;
        public int WgslAlign { get; } = wgslAlign;
        public bool HasRuntimeArray { get; } = hasRuntimeArray;
    }

    public static void ValidateBindings(
        ClassDeclarationSyntax shaderClass,
        SemanticModel semanticModel,
        IReadOnlyDictionary<uint, BindGroupInfo> bindGroups,
        IReadOnlyDictionary<string, StructDeclarationSyntax> localStructs,
        Action<DiagnosticDescriptor, Location, object[]> report)
    {
        var reported = new HashSet<string>();
        var fieldsByName = shaderClass.Members
            .OfType<FieldDeclarationSyntax>()
            .SelectMany(f => f.Declaration.Variables.Select(v => (Name: v.Identifier.Text, Field: f)))
            .ToDictionary(x => x.Name, x => x.Field);

        foreach (var group in bindGroups.Values)
        foreach (var entry in group.Entries)
        {
            if (entry.BindingType is not (BindingType.Uniform or BindingType.Storage or BindingType.ReadOnlyStorage))
                continue;

            if (!fieldsByName.TryGetValue(entry.Name, out var fieldSyntax))
                continue;

            var isUniform = entry.BindingType == BindingType.Uniform;
            ValidateStructType(fieldSyntax.Declaration.Type, fieldSyntax.GetLocation(), isUniform,
                semanticModel, localStructs, reported, report);
        }
    }

    private static LayoutInfo? ValidateStructType(
        TypeSyntax typeSyntax,
        Location fallbackLocation,
        bool isUniform,
        SemanticModel semanticModel,
        IReadOnlyDictionary<string, StructDeclarationSyntax> localStructs,
        HashSet<string> reported,
        Action<DiagnosticDescriptor, Location, object[]> report)
    {
        if (typeSyntax is ArrayTypeSyntax arraySyntax)
        {
            var elem = ResolveTypeLayout(arraySyntax.ElementType, fallbackLocation, isUniform,
                semanticModel, localStructs, reported, report);
            if (elem is null) return null;
            return new LayoutInfo(0, 0, elem.Value.WgslAlign, hasRuntimeArray: true);
        }

        if (TryGetBuiltinLayout(typeSyntax.ToString(), out var builtin))
            return builtin;

        var rawName = UnqualifiedName(typeSyntax);
        if (localStructs.TryGetValue(rawName, out var localDecl))
        {
            return ValidateLocalStruct(localDecl, isUniform, semanticModel, localStructs, reported, report);
        }

        if (semanticModel.GetTypeInfo(typeSyntax).Type is INamedTypeSymbol named && named.TypeKind == TypeKind.Struct)
        {
            // Check if the imported struct has source syntax in the current compilation so diagnostics point to its field.
            if (named.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is StructDeclarationSyntax externalDecl &&
                externalDecl.ParameterList is not null)
            {
                var externalModel = semanticModel.Compilation.GetSemanticModel(externalDecl.SyntaxTree);
                return ValidateLocalStruct(externalDecl, isUniform, externalModel, localStructs, reported, report);
            }

            return ValidateMetadataStruct(named, fallbackLocation, isUniform, reported, report);
        }

        return null;
    }

    private static LayoutInfo? ResolveTypeLayout(
        TypeSyntax typeSyntax,
        Location fallbackLocation,
        bool isUniform,
        SemanticModel semanticModel,
        IReadOnlyDictionary<string, StructDeclarationSyntax> localStructs,
        HashSet<string> reported,
        Action<DiagnosticDescriptor, Location, object[]> report)
    {
        if (TryGetBuiltinLayout(typeSyntax.ToString(), out var builtin))
            return builtin;

        return ValidateStructType(typeSyntax, fallbackLocation, isUniform, semanticModel, localStructs, reported, report);
    }

    private static LayoutInfo? ValidateLocalStruct(
        StructDeclarationSyntax decl,
        bool isUniform,
        SemanticModel semanticModel,
        IReadOnlyDictionary<string, StructDeclarationSyntax> localStructs,
        HashSet<string> reported,
        Action<DiagnosticDescriptor, Location, object[]> report)
    {
        if (decl.ParameterList is null) return null;

        var key = $"{decl.Identifier.Text}:{decl.SyntaxTree.FilePath}:{decl.SpanStart}:{(isUniform ? "U" : "S")}";
        var shouldReport = reported.Add(key);

        var csharpOffset = 0;
        var wgslOffset = 0;
        var structAlign = 4;
        var hasRuntimeArray = false;
        var valid = true;

        foreach (var param in decl.ParameterList.Parameters)
        {
            if (param.Type is null)
            {
                valid = false;
                break;
            }

            var fieldName = param.Identifier.Text;
            var isArray = param.Type is ArrayTypeSyntax;
            var fieldLayout = ResolveTypeLayout(param.Type, param.GetLocation(), isUniform,
                semanticModel, localStructs, reported, report);
            if (fieldLayout is null)
            {
                valid = false;
                break;
            }

            var layout = fieldLayout.Value;
            var fieldAlign = layout.WgslAlign;
            // In WGSL uniform address space, a struct member of struct type requires 16-byte alignment.
            if (isUniform && !isArray && !IsBuiltinType(param.Type.ToString()))
                fieldAlign = AlignUp(fieldAlign, 16);

            structAlign = Math.Max(structAlign, fieldAlign);
            var alignedWgslOffset = AlignUp(wgslOffset, fieldAlign);

            if (shouldReport && alignedWgslOffset != csharpOffset)
            {
                report(WgslGeneratorRules.UnpaddedBufferFieldRule, param.GetLocation(),
                    [fieldName, decl.Identifier.Text, csharpOffset, alignedWgslOffset, fieldAlign]);
                // Keep advancing from WGSL's offset after reporting the first mismatch so we don't spam every field after it.
                shouldReport = false;
            }

            if (layout.HasRuntimeArray)
            {
                hasRuntimeArray = true;
                wgslOffset = alignedWgslOffset;
                break;
            }

            if (shouldReport && layout.CSharpSize != layout.WgslSize)
            {
                report(WgslGeneratorRules.BufferFieldSizeMismatchRule, param.GetLocation(),
                    [fieldName, decl.Identifier.Text, layout.CSharpSize, layout.WgslSize]);
                shouldReport = false;
            }

            csharpOffset += layout.CSharpSize;
            wgslOffset = alignedWgslOffset + layout.WgslSize;
        }

        if (!valid) return null;
        if (hasRuntimeArray)
            return new LayoutInfo(csharpOffset, wgslOffset, structAlign, hasRuntimeArray: true);

        var wgslStructSize = AlignUp(wgslOffset, structAlign);
        if (shouldReport && csharpOffset != wgslStructSize)
        {
            report(WgslGeneratorRules.BufferStructTrailingPaddingRule, decl.Identifier.GetLocation(),
                [decl.Identifier.Text, csharpOffset, wgslStructSize, structAlign]);
        }

        return new LayoutInfo(csharpOffset, wgslStructSize, structAlign);
    }

    private static LayoutInfo? ValidateMetadataStruct(
        INamedTypeSymbol symbol,
        Location fallbackLocation,
        bool isUniform,
        HashSet<string> reported,
        Action<DiagnosticDescriptor, Location, object[]> report)
    {
        var key = $"{symbol.ToDisplayString()}:{(isUniform ? "U" : "S")}";
        var shouldReport = reported.Add(key);

        var fields = symbol.GetMembers().OfType<IFieldSymbol>()
            .Where(f => !f.IsStatic && !f.IsImplicitlyDeclared)
            .ToList();
        if (fields.Count == 0) return null;

        var csharpOffset = 0;
        var wgslOffset = 0;
        var structAlign = 4;
        var hasRuntimeArray = false;

        foreach (var field in fields)
        {
            var isArray = field.Type is IArrayTypeSymbol;
            var fieldLayout = ResolveSymbolLayout(field.Type, fallbackLocation, isUniform, reported, report);
            if (fieldLayout is null) return null;

            var layout = fieldLayout.Value;
            var fieldAlign = layout.WgslAlign;
            if (isUniform && !isArray && !IsBuiltinSymbol(field.Type))
                fieldAlign = AlignUp(fieldAlign, 16);

            structAlign = Math.Max(structAlign, fieldAlign);
            var alignedWgslOffset = AlignUp(wgslOffset, fieldAlign);

            if (shouldReport && alignedWgslOffset != csharpOffset)
            {
                report(WgslGeneratorRules.UnpaddedBufferFieldRule, fallbackLocation,
                    [field.Name, symbol.Name, csharpOffset, alignedWgslOffset, fieldAlign]);
                shouldReport = false;
            }

            if (layout.HasRuntimeArray)
            {
                hasRuntimeArray = true;
                wgslOffset = alignedWgslOffset;
                break;
            }

            if (shouldReport && layout.CSharpSize != layout.WgslSize)
            {
                report(WgslGeneratorRules.BufferFieldSizeMismatchRule, fallbackLocation,
                    [field.Name, symbol.Name, layout.CSharpSize, layout.WgslSize]);
                shouldReport = false;
            }

            csharpOffset += layout.CSharpSize;
            wgslOffset = alignedWgslOffset + layout.WgslSize;
        }

        if (hasRuntimeArray)
            return new LayoutInfo(csharpOffset, wgslOffset, structAlign, hasRuntimeArray: true);

        var wgslStructSize = AlignUp(wgslOffset, structAlign);
        if (shouldReport && csharpOffset != wgslStructSize)
        {
            report(WgslGeneratorRules.BufferStructTrailingPaddingRule, fallbackLocation,
                [symbol.Name, csharpOffset, wgslStructSize, structAlign]);
        }

        return new LayoutInfo(csharpOffset, wgslStructSize, structAlign);
    }

    private static LayoutInfo? ResolveSymbolLayout(
        ITypeSymbol type,
        Location fallbackLocation,
        bool isUniform,
        HashSet<string> reported,
        Action<DiagnosticDescriptor, Location, object[]> report)
    {
        if (type is IArrayTypeSymbol array)
        {
            var elem = ResolveSymbolLayout(array.ElementType, fallbackLocation, isUniform, reported, report);
            if (elem is null) return null;
            return new LayoutInfo(0, 0, elem.Value.WgslAlign, hasRuntimeArray: true);
        }

        if (TryGetBuiltinLayout(type.Name, out var builtin))
            return builtin;

        if (type is INamedTypeSymbol named && named.TypeKind == TypeKind.Struct)
            return ValidateMetadataStruct(named, fallbackLocation, isUniform, reported, report);

        return null;
    }

    private static bool IsBuiltinType(string typeName) => TryGetBuiltinLayout(typeName, out _);

    private static bool IsBuiltinSymbol(ITypeSymbol type) => TryGetBuiltinLayout(type.Name, out _);

    private static bool TryGetBuiltinLayout(string typeName, out LayoutInfo layout)
    {
        switch (typeName)
        {
            case "f32" or "float" or "Single" or "u32" or "uint" or "UInt32" or "i32" or "int" or "Int32"
                or "atomic<u32>" or "atomic<i32>" or "atomic_u32" or "atomic_i32":
                layout = new LayoutInfo(4, 4, 4);
                return true;
            case "vec2" or "vec2f" or "uvec2" or "ivec2" or "Vector2":
                layout = new LayoutInfo(8, 8, 8);
                return true;
            case "vec3" or "vec3f" or "uvec3" or "ivec3" or "Vector3":
                layout = new LayoutInfo(12, 12, 16);
                return true;
            case "vec4" or "vec4f" or "uvec4" or "ivec4" or "Vector4":
                layout = new LayoutInfo(16, 16, 16);
                return true;
            case "mat2":
                layout = new LayoutInfo(16, 16, 8);
                return true;
            case "mat3":
                layout = new LayoutInfo(36, 48, 16);
                return true;
            case "mat4" or "Matrix4x4":
                layout = new LayoutInfo(64, 64, 16);
                return true;
            default:
                layout = default;
                return false;
        }
    }

    private static string UnqualifiedName(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax q => q.Right.Identifier.Text,
        AliasQualifiedNameSyntax a => a.Name.Identifier.Text,
        _ => type.ToString(),
    };

    private static int AlignUp(int offset, int alignment) =>
        alignment <= 1 ? offset : (offset + alignment - 1) / alignment * alignment;
}
