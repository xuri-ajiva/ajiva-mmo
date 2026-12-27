using Microsoft.CodeAnalysis;
using System.Collections.Immutable;

namespace Engine.Generators.Wgsl
{
    public static class WgslGeneratorRules
    {
        private const string Category = "WgslGenerator";

        public static readonly DiagnosticDescriptor MismatchedShadersRule = new(
            id: "WGSL001",
            title: "Mismatched Shaders",
            messageFormat: "Fragment shader does not use vertex shader output",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor MultipleFragmentOutputsRule = new(
            id: "WGSL002",
            title: "Multiple Fragment Outputs",
            messageFormat: "Fragment shader has multiple output structs, using '{0}' as output",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor UnsupportedSyntaxNodeRule = new(
            id: "WGSL003",
            title: "Unsupported Syntax Node",
            messageFormat: "The C# syntax node '{0}' is not supported for WGSL generation",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor NestedClassesNotAllowedRule = new(
            id: "WGSL004",
            title: "Nested Classes Not Allowed",
            messageFormat: "Nested classes are not supported in WGSL. Please use structs instead.",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor UnsupportedTextureFormatRule = new(
            id: "WGSL005",
            title: "Unsupported Texture Format",
            messageFormat: "Unsupported texture type '{0}'. Cannot determine WGSL texture format.",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor MissingAttributeArgumentRule = new(
            id: "WGSL006",
            title: "Missing Attribute Argument",
            messageFormat: "The attribute '{0}' requires an argument",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor UnknownBindingTypeRule = new(
            id: "WGSL007",
            title: "Unknown Binding Type",
            messageFormat: "Unknown binding type '{0}'",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor InvalidSamplerBindingModeRule = new(
            id: "WGSL008",
            title: "Invalid Sampler Binding Mode",
            messageFormat: "Sampler must have filtering, non-filtering, or comparison access",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor UnexpectedAttributeArgumentSyntaxRule = new(
            id: "WGSL009",
            title: "Unexpected Attribute Argument Syntax",
            messageFormat: "Unexpected syntax '{0}' for attribute argument",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor UndefinedBindingTypeRule = new(
            id: "WGSL010",
            title: "Undefined Binding Type",
            messageFormat: "Binding type must be defined for field '{0}'",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor InvalidBindingTypeEnumValueRule = new(
            id: "WGSL011",
            title: "Invalid Binding Type Enum Value",
            messageFormat: "Invalid BindingType enum value encountered for field '{0}'",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor UnsupportedAttributeRule = new(
            id: "WGSL012",
            title: "Unsupported Attribute",
            messageFormat: "The attribute '{0}' is not implemented",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor UnknownAttributeNameRule = new(
            id: "WGSL013",
            title: "Unknown Attribute Name",
            messageFormat: "The attribute name '{0}' is not recognized",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor UnsupportedInvocationExpressionRule = new(
            id: "WGSL014",
            title: "Unsupported Invocation Expression",
            messageFormat: "Only generic and identifier names are supported for invocation expressions. Found '{0}'.",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor MethodNameCasingChangedRule = new(
            id: "WGSL015",
            title: "Method Name Casing Changed",
            messageFormat: "Method name '{0}' was changed to '{1}' to match WGSL conventions",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor UnknownMethodCallRule = new(
            id: "WGSL016",
            title: "Unknown Method Call",
            messageFormat: "Unknown method '{0}'",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor IncompleteVariableDeclarationHandlingRule = new(
            id: "WGSL017",
            title: "Incomplete Variable Declaration Handling",
            messageFormat: "Variable declaration handling is incomplete and may produce incorrect WGSL",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true);
        
        public static readonly DiagnosticDescriptor MethodCallNotValidatedRule = new(
            id: "WGSL018",
            title: "Math Method Call",
            messageFormat: "Method call '{0}' was not validated as it is on known type '{1}', but still may not be supported in WGSL",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Info,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor EmptyReturnStatementRule = new(
            id: "WGSL019",
            title: "Empty Return Statement",
            messageFormat: "Empty return did you intend discard;? use discard(); instead",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor UnknownGpuApiRule = new(
            id: "WGSL020",
            title: "Unknown GPU API",
            messageFormat: "WgslGeneratorApi '{0}' is not supported; use WebGpuSharp",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor UnknownVertexFormatRule = new(
            id: "WGSL021",
            title: "Unknown Vertex Format",
            messageFormat: "[VertexFormat{0}] needs a VertexInputFormat member, for example VertexInputFormat.Unorm8x4",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor VertexFormatMismatchRule = new(
            id: "WGSL022",
            title: "Vertex Format Mismatch",
            messageFormat: "Vertex format {0} cannot be read as '{1}': the component type (float, uint, sint) and the component count must match",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor VertexFormatOutsideVertexInputRule = new(
            id: "WGSL023",
            title: "Vertex Format Without Effect",
            messageFormat: "[VertexFormat] on '{0}' has no effect: only vertex shader input structs are read from vertex buffers",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor UnsupportedVertexInputTypeRule = new(
            id: "WGSL024",
            title: "Unsupported Vertex Input Type",
            messageFormat: "'{0}' cannot be a vertex input; use a scalar or a 2-4 component vector of f32, u32 or i32",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor ImportOnNonShaderRule = new(
            id: "WGSL025",
            title: "Transitive Import Not Allowed",
            messageFormat: "[WgslImport] is only allowed on [GenerateShader] classes; list all imports directly on the shader instead of chaining imports",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor InvalidImportTargetRule = new(
            id: "WGSL026",
            title: "Invalid WGSL Import Target",
            messageFormat: "'{0}' cannot be imported: mark it with [GenerateWgsl]",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor DuplicateImportRule = new(
            id: "WGSL027",
            title: "Duplicate WGSL Import",
            messageFormat: "'{0}' is imported more than once",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor MissingImportRule = new(
            id: "WGSL028",
            title: "Missing WGSL Import",
            messageFormat: "'{0}' requires [WgslImport(typeof({1}))] directly on the shader",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor CrossHelperCallNotAllowedRule = new(
            id: "WGSL029",
            title: "Cross-Helper Call Not Allowed",
            messageFormat: "[GenerateWgsl] helper '{0}' cannot call another [GenerateWgsl] helper '{1}' (keep imports non-transitive)",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor InvalidWgslHelperMemberRule = new(
            id: "WGSL030",
            title: "Invalid WGSL Helper Member",
            messageFormat: "[GenerateWgsl] class '{0}' cannot declare shader entry points or bindings; keep those on [GenerateShader]",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor DuplicateImportedSymbolRule = new(
            id: "WGSL031",
            title: "Duplicate Imported WGSL Symbol",
            messageFormat: "Imported WGSL symbol '{0}' is declared by both '{1}' and '{2}'",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor UnpaddedBufferFieldRule = new(
            id: "WGSL032",
            title: "Unpadded Buffer Struct Field",
            messageFormat: "Field '{0}' of '{1}' is at byte offset {2} in C# but offset {3} in WGSL (alignment {4}); add explicit padding or reorder fields",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor BufferFieldSizeMismatchRule = new(
            id: "WGSL033",
            title: "Buffer Struct Field Size Mismatch",
            messageFormat: "Field '{0}' of '{1}' is {2} bytes in C# but {3} bytes in WGSL; replace with explicitly padded columns or fields",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor BufferStructTrailingPaddingRule = new(
            id: "WGSL034",
            title: "Unpadded Buffer Struct Size",
            messageFormat: "Struct '{0}' is {1} bytes in C# but {2} bytes in WGSL (alignment {3}); add trailing padding so buffer size and array stride match",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor ReferenceParameterRule = new(
            id: "WGSL035",
            title: "Reference Parameter",
            messageFormat: "Parameter '{0}' is passed by reference, which WGSL parameters can't be; return the new value instead",
            category: Category,
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);
    }
}
