using System;
using System.CodeDom.Compiler;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Engine.Generators.Wgsl;

[Flags]
public enum ShaderStage : int
{
    None = 0x0,
    Vertex = 0x1,
    Fragment = 0x2,
    Compute = 0x4,
    Force32 = 0x7FFFFFFF,
}

/// <summary>
/// Represents a binding group in the shader
/// </summary>
public class BindGroupInfo
{
    public uint GroupId { get; set; }
    public List<BindingEntryInfo> Entries { get; } = new();
}

/// <summary>
/// Represents a binding entry in a binding group
/// </summary>
public class BindingEntryInfo
{
    public uint Binding { get; set; }
    public string Name { get; set; } = string.Empty;
    public string TypeName { get; set; } = string.Empty;
    public string? TextureFormat { get; set; }
    public BindingType BindingType { get; set; }

    /// <summary>The buffer's struct ends in a runtime-sized array, so its C# size says nothing about the buffer.</summary>
    public bool IsRuntimeSized { get; set; }

    public ShaderStage Visibility { get; set; } = ShaderStage.Fragment | ShaderStage.Vertex;
}

/// <summary>
/// Represents a vertex attribute in the shader
/// </summary>
public class VertexAttributeInfo
{
    public string Name { get; set; } = string.Empty;
    public uint Location { get; set; }
    public string TypeName { get; set; } = string.Empty;

    /// <summary>A WebGPU <c>VertexFormat</c> member name; see <see cref="VertexFormats"/>.</summary>
    public string FormatName { get; set; } = string.Empty;

    public string StructName { get; set; } = string.Empty;

    /// <summary>The C# type whose memory layout matches the vertex buffer: the struct itself, or its Packed struct.</summary>
    public string? LayoutTypeName { get; set; }
}

/// <summary>
/// Represents shader entry points
/// </summary>
public class ShaderEntryInfo
{
    public TypeInOut? Vertex { get; set; }
    public TypeInOut? Fragment { get; set; }
    public TypeInOut? Compute { get; set; }
}

/// <summary>
/// Types of bindings
/// </summary>
public enum BindingType
{
    Undefined,

    // BufferBindingType
    Uniform,
    Storage,
    ReadOnlyStorage,

    // SamplerBindingType
    Filtering,
    NonFiltering,
    Comparison,

    // for texture
    Texture,

    // WriteOnly
    StorageTexture,
}

public enum AttributeType
{
    Builtin,
    Location,
    VertexShader,
    FragmentShader,
    ComputeShader,
    WorkgroupSize,
    Group,
    Binding,
    BindingMode,
    VertexFormat,
}

public class TypeInOut
{
    public required string EntryPoint { get; set; }
    public required string ReturnType { get; set; }
    public required string[] Parameters { get; set; }

    public required CSharpSyntaxNode Node { get; set; }
}

public enum VisitorMode
{
    Generate,
    Analyze
}

internal class WgslVisitor : CSharpSyntaxVisitor
{
    private readonly SemanticModel _semanticModel;
    private readonly TypeDeclarationSyntax _rootTypeSyntax;
    private readonly INamedTypeSymbol? _currentTypeSymbol;
    private readonly IReadOnlyList<WgslImportInfo> _imports;
    private readonly Dictionary<string, WgslImportInfo> _importedByName = new();
    private readonly HashSet<string> _importedQualified = new();
    private readonly List<INamedTypeSymbol> _referencedWgslStructs = new();
    private readonly HashSet<string> _referencedWgslStructNames = new();
    private readonly List<(string Method, int ParameterIndex)> _unfilterableTextureParams = new();
    private readonly bool _isStandalone;
    private readonly bool _isStandaloneVertexInput;
    private readonly StringBuilder _builder;
    private readonly IndentedTextWriter _writer;
    private readonly TypeMapper _typemapper = new();
    private readonly VisitorMode _mode;
    private readonly List<Diagnostic> _diagnostics = new();

    // Collection of binding groups
    private readonly Dictionary<uint, BindGroupInfo> _bindGroups = new();

    // Fast lockup of Uniforms
    private readonly Dictionary<string, BindingEntryInfo> _uniforms = new();

    // Collection of input attributes
    private readonly List<List<VertexAttributeInfo>> _inAttributes = new();

    // Collection of output attributes
    private List<VertexAttributeInfo>? _outAttribute;

    // Collection of shader structs
    private readonly Dictionary<string, List<VertexAttributeInfo>> _structAttributes = new();

    private readonly List<MemberDeclarationSyntax> _generatedStructs = new();

    private ShaderEntryInfo _entryPoints = new();

    private uint _vertexInCounter = 0;
    private uint _varyngsCounter = 0;
    private uint _targetCounter = 0;

    // Builder offset of every write and the 1-based C# line it came from (0: none), for the WGSL to C# source map.
    private readonly List<(int Offset, int Line)> _writeOrigins = new();
    private int _sourceLine;

    /// <param name="semanticModel">
    /// The model of the type's syntax tree. Share one between visitors: every new model binds the methods again, for
    /// each call in them.
    /// </param>
    public WgslVisitor(SemanticModel semanticModel, TypeDeclarationSyntax rootTypeSyntax, VisitorMode mode,
        IReadOnlyList<WgslImportInfo>? imports = null, bool isStandalone = false, bool isStandaloneVertexInput = false)
    {
        _semanticModel = semanticModel;
        _rootTypeSyntax = rootTypeSyntax;
        _currentTypeSymbol = semanticModel.GetDeclaredSymbol(rootTypeSyntax);
        _imports = imports ?? [];
        _isStandalone = isStandalone;
        _isStandaloneVertexInput = isStandaloneVertexInput;
        _builder = new StringBuilder();
        _writer = new IndentedTextWriter(new StringWriter(_builder));
        _mode = mode;

        foreach (var import in _imports)
        {
            _importedQualified.Add(import.QualifiedName);
            if (import.IsStruct)
            {
                _importedByName[import.Name] = import;
                _typemapper.UserTypes.Add(import.Name);
            }
            else
            {
                foreach (var method in import.Methods)
                    _typemapper.KnownMethods.Add(method);
            }
        }
    }

    public IReadOnlyList<Diagnostic> GetDiagnostics() => _diagnostics;

    public IReadOnlyList<INamedTypeSymbol> GetReferencedWgslStructs() => _referencedWgslStructs;

    public IReadOnlyList<(string Method, int ParameterIndex)> GetUnfilterableTextureParams() => _unfilterableTextureParams;

    public IReadOnlyDictionary<uint, BindGroupInfo> GetBindingGroups() => _bindGroups;

    public IReadOnlyList<IReadOnlyList<VertexAttributeInfo>> GetInputAttributes() => _inAttributes;

    public IReadOnlyList<VertexAttributeInfo>? GetOutputAttribute() => _outAttribute;

    public ShaderEntryInfo GetEntryPoints() => _entryPoints;

    public IReadOnlyDictionary<string, List<VertexAttributeInfo>> GetStructAttributes() => _structAttributes;

    public IReadOnlyList<MemberDeclarationSyntax> GetGeneratedStructs() => _generatedStructs;


    public string GetResult()
    {
        _writer.Flush();
        return _builder.ToString();
    }

    /// <summary>
    /// The 1-based C# line of every line of <see cref="GetResult"/>, 0 where a line has no C# origin. A line maps to
    /// the write that produced its first non-whitespace character.
    /// </summary>
    public int[] GetSourceMap()
    {
        var wgsl = GetResult();
        var map = new List<int>();
        var origin = 0;
        for (var lineStart = 0; lineStart <= wgsl.Length;)
        {
            var lineEnd = wgsl.IndexOf('\n', lineStart);
            if (lineEnd < 0) lineEnd = wgsl.Length;

            var content = lineStart;
            while (content < lineEnd && char.IsWhiteSpace(wgsl[content])) content++;
            while (origin + 1 < _writeOrigins.Count && _writeOrigins[origin + 1].Offset <= content) origin++;
            map.Add(_writeOrigins.Count > 0 && _writeOrigins[origin].Offset <= content ? _writeOrigins[origin].Line : 0);

            lineStart = lineEnd + 1;
        }

        return map.ToArray();
    }

    public override void Visit(SyntaxNode? node)
    {
        if (node is null) return;

        var outer = _sourceLine;
        _sourceLine = LineOf(node);
        base.Visit(node);
        _sourceLine = outer;
    }

    private static int LineOf(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    private void RecordOrigin()
    {
        _writeOrigins.Add((_builder.Length, _sourceLine));
    }


    private void Report(DiagnosticDescriptor descriptor, Location location, params object[]? messageArgs)
    {
        if (_mode == VisitorMode.Analyze)
        {
            _diagnostics.Add(Diagnostic.Create(descriptor, location, messageArgs));
        }
    }

    private void Write(string text)
    {
        if (_mode == VisitorMode.Generate)
        {
            RecordOrigin();
            _writer.Write(text);
        }
    }

    private void Write(char text)
    {
        if (_mode == VisitorMode.Generate)
        {
            RecordOrigin();
            _writer.Write(text);
        }
    }

    private void WriteLine(string text = "")
    {
        if (_mode == VisitorMode.Generate)
        {
            RecordOrigin();
            _writer.WriteLine(text);
        }
    }

    public override void DefaultVisit(SyntaxNode node)
    {
        Report(WgslGeneratorRules.UnsupportedSyntaxNodeRule, node.GetLocation(), node.GetType().Name);
    }

    private TypeInOut ParseInOut(MethodDeclarationSyntax syntax) => new()
    {
        EntryPoint = syntax.Identifier.Text,
        ReturnType = _typemapper.Map(syntax.ReturnType),
        Parameters = syntax.ParameterList.Parameters
            .Select(p => _typemapper.Map(p.Type!))
            .ToArray(),
        Node = syntax.ParameterList
    };

    #region Visitor

    public void VisitStandaloneStruct(StructDeclarationSyntax node)
    {
        CollectReferencedWgslStructs(node);
        VisitStructDeclaration(node);
    }

    public void VisitStandaloneHelperClass(ClassDeclarationSyntax node)
    {
        CollectReferencedWgslStructs(node);
        foreach (var field in node.Members.OfType<FieldDeclarationSyntax>())
            Report(WgslGeneratorRules.InvalidWgslHelperMemberRule, field.GetLocation(), node.Identifier.Text);
        foreach (var nested in node.Members.OfType<TypeDeclarationSyntax>())
            Report(WgslGeneratorRules.InvalidWgslHelperMemberRule, nested.GetLocation(), node.Identifier.Text);

        var methods = node.Members.OfType<MethodDeclarationSyntax>().ToList();
        foreach (var method in methods)
        {
            _typemapper.KnownMethods.Add(method.Identifier.Text);
            foreach (var attr in method.AttributeLists.SelectMany(x => x.Attributes))
            {
                var type = GetAttributeType(attr);
                if (type is AttributeType.VertexShader or AttributeType.FragmentShader or AttributeType.ComputeShader
                    or AttributeType.WorkgroupSize)
                    Report(WgslGeneratorRules.InvalidWgslHelperMemberRule, attr.GetLocation(), node.Identifier.Text);
            }
        }

        foreach (var method in methods)
        {
            for (var i = 0; i < method.ParameterList.Parameters.Count; i++)
            {
                var param = method.ParameterList.Parameters[i];
                if (param.Type?.ToString().Contains("texture_") == true &&
                    !param.Type.ToString().Contains("depth") &&
                    IsUnfilterableTextureUse(method, param.Identifier.Text))
                {
                    _unfilterableTextureParams.Add((method.Identifier.Text, i));
                }
            }

            Visit(method);
        }
    }

    private void CollectReferencedWgslStructs(SyntaxNode root)
    {
        var reportedMissing = new HashSet<string>();
        foreach (var typeSyntax in root.DescendantNodes().OfType<TypeSyntax>())
        {
            // Inspect leaf/array types once rather than every component of a qualified name.
            if (typeSyntax.Parent is QualifiedNameSyntax) continue;
            var symbol = _semanticModel.GetTypeInfo(typeSyntax).Type;
            while (symbol is IArrayTypeSymbol array) symbol = array.ElementType;
            if (symbol is not INamedTypeSymbol named) continue;
            if (SymbolEqualityComparer.Default.Equals(named, _currentTypeSymbol)) continue;
            if (!WgslImportInfo.HasAttribute(named, WgslImportInfo.GenerateWgslAttribute)) continue;

            var qualified = WgslImportInfo.FullName(named);
            if (_isStandalone)
            {
                if (named.TypeKind == TypeKind.Struct)
                {
                    _typemapper.UserTypes.Add(named.Name);
                    if (_referencedWgslStructNames.Add(qualified))
                        _referencedWgslStructs.Add(named);
                }
            }
            else if (!_importedQualified.Contains(qualified))
            {
                // Keep visiting cleanly so WGSL028 is reported instead of crashing TypeMapper.
                _typemapper.UserTypes.Add(named.Name);
                if (reportedMissing.Add(qualified))
                {
                    Report(WgslGeneratorRules.MissingImportRule, typeSyntax.GetLocation(),
                        _rootTypeSyntax.Identifier.Text, named.Name);
                }
            }
        }
    }

    // this is only allowed for the origional class declle;
    public override void VisitClassDeclaration(ClassDeclarationSyntax node)
    {
        if (node != _rootTypeSyntax)
        {
            Report(WgslGeneratorRules.NestedClassesNotAllowedRule, node.GetLocation());
        }

        foreach (var member in node.Members.OfType<TypeDeclarationSyntax>())
        {
            _typemapper.UserTypes.Add(member.Identifier.Text);
        }

        CollectReferencedWgslStructs(node);

        foreach (var syntax in node.Members.OfType<MethodDeclarationSyntax>())
        {
            foreach (var attribute in syntax.AttributeLists.SelectMany(x => x.Attributes))
            {
                var type = GetAttributeType(attribute);
                switch (type)
                {
                    case AttributeType.VertexShader:
                        _entryPoints.Vertex = ParseInOut(syntax);
                        break;

                    case AttributeType.FragmentShader:
                        _entryPoints.Fragment = ParseInOut(syntax);
                        break;

                    case AttributeType.ComputeShader:
                        _entryPoints.Compute = ParseInOut(syntax);
                        break;
                }
            }
        }

        // Imported [VertexInput] structs referenced as vertex shader parameters supply their own attribute layouts.
        if (_entryPoints.Vertex is { } vertexEntry)
        {
            foreach (var paramType in vertexEntry.Parameters)
            {
                if (_importedByName.TryGetValue(paramType, out var import) && import.IsVertexInput &&
                    import.VertexAttributes.Count > 0)
                {
                    _inAttributes.Add(import.VertexAttributes.ToList());
                }
            }
        }

        if (_entryPoints is { Vertex: { } vertex, Fragment: { } fragment })
        {
            if (!fragment.Parameters.Contains(vertex.ReturnType))
            {
                Report(WgslGeneratorRules.MismatchedShadersRule, fragment.Node.GetLocation());
            }
        }

        if (_imports.Count == 0)
            WriteLine("//<auto-generated>");

        WriteLine("\n// <begin-declarations/>\n");
        foreach (var member in node.Members.OfType<TypeDeclarationSyntax>())
        {
            Visit(member);
        }

        WriteLine("\n// <begin-fields/>\n");
        foreach (var member in node.Members.OfType<FieldDeclarationSyntax>())
        {
            Visit(member);
        }

        WriteLine("\n// <begin-methods/>\n");
        foreach (var method in node.Members.OfType<MethodDeclarationSyntax>())
        {
            Visit(method);
        }

        ComputeBindingVisibility(node);
        if (_mode == VisitorMode.Analyze)
        {
            var localStructs = node.Members
                .OfType<StructDeclarationSyntax>()
                .ToDictionary(s => s.Identifier.Text, s => s);
            BufferLayoutChecker.ValidateBindings(node, _semanticModel, _bindGroups, localStructs,
                (rule, location, args) => Report(rule, location, args));
        }

        WriteLine("\n// <end-type/>\n");
    }

    /// <summary>
    /// Computes each binding's <see cref="BindingEntryInfo.Visibility"/> by walking from each declared entry point
    /// through the local helper call graph. Unused bindings (for example placeholders in a shared group layout) fall
    /// back to the shader's declared entry-point stages.
    /// </summary>
    private void ComputeBindingVisibility(ClassDeclarationSyntax node)
    {
        var bindingByName = new Dictionary<string, BindingEntryInfo>();
        foreach (var group in _bindGroups.Values)
        foreach (var entry in group.Entries)
        {
            entry.Visibility = ShaderStage.None;
            bindingByName[entry.Name] = entry;
        }

        if (bindingByName.Count == 0) return;

        var methods = node.Members.OfType<MethodDeclarationSyntax>().ToList();
        var methodsByName = new Dictionary<string, List<MethodDeclarationSyntax>>();
        var entryStageMethods = new List<(ShaderStage Stage, MethodDeclarationSyntax Method)>();
        var declaredStages = ShaderStage.None;

        foreach (var method in methods)
        {
            if (!methodsByName.TryGetValue(method.Identifier.Text, out var list))
                methodsByName[method.Identifier.Text] = list = new List<MethodDeclarationSyntax>();
            list.Add(method);

            foreach (var attr in method.AttributeLists.SelectMany(a => a.Attributes))
            {
                var stage = GetAttributeType(attr) switch
                {
                    AttributeType.VertexShader => ShaderStage.Vertex,
                    AttributeType.FragmentShader => ShaderStage.Fragment,
                    AttributeType.ComputeShader => ShaderStage.Compute,
                    _ => ShaderStage.None,
                };
                if (stage == ShaderStage.None) continue;
                declaredStages |= stage;
                entryStageMethods.Add((stage, method));
            }
        }

        foreach (var (stage, entryMethod) in entryStageMethods)
        {
            var visited = new HashSet<MethodDeclarationSyntax>();
            var queue = new Queue<MethodDeclarationSyntax>();
            visited.Add(entryMethod);
            queue.Enqueue(entryMethod);

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                var shadowed = new HashSet<string>(current.ParameterList.Parameters.Select(p => p.Identifier.Text));
                foreach (var local in current.DescendantNodes().OfType<VariableDeclaratorSyntax>())
                    shadowed.Add(local.Identifier.Text);

                foreach (var id in current.DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    // Ignore member names on the right side of a dot (for example foo.bar), unless it's `this.bar`.
                    if (id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id &&
                        ma.Expression is not ThisExpressionSyntax)
                        continue;

                    var name = id.Identifier.Text;
                    if (!shadowed.Contains(name) && bindingByName.TryGetValue(name, out var entry))
                        entry.Visibility |= stage;
                }

                foreach (var call in current.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var calleeName = call.Expression switch
                    {
                        IdentifierNameSyntax id => id.Identifier.Text,
                        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: IdentifierNameSyntax id } => id.Identifier.Text,
                        _ => null,
                    };
                    if (calleeName is null || !methodsByName.TryGetValue(calleeName, out var targets))
                        continue;

                    foreach (var target in targets)
                    {
                        if (visited.Add(target))
                            queue.Enqueue(target);
                    }
                }
            }
        }

        foreach (var entry in bindingByName.Values)
        {
            if (entry.Visibility == ShaderStage.None)
                entry.Visibility = declaredStages;
            if (entry.BindingType is BindingType.Storage or BindingType.StorageTexture)
                entry.Visibility &= ~ShaderStage.Vertex;
        }
    }


    private static bool IsIntegral(string wgslType) =>
        wgslType is "u32" or "i32" || wgslType.EndsWith("<u32>") || wgslType.EndsWith("<i32>");

    public override void VisitStructDeclaration(StructDeclarationSyntax node)
    {
        var structName = node.Identifier.Text;
        _typemapper.UserTypes.Add(structName);
        WriteLine($"struct {structName} {{");

        var attributeList = new List<VertexAttributeInfo>();
        _structAttributes[structName] = attributeList;

        var fieldsImplementation = StructDeclaration(Identifier(structName))
            .WithModifiers(node.Modifiers);

        // Only entry point inputs and outputs carry @location; Tint rejects it elsewhere, for example on a matrix in a
        // uniform struct.
        uint dummy = 0;
        ref var counter = ref dummy;
        var isStageIo = true;
        var isVaryings = _entryPoints.Vertex?.ReturnType == structName;
        if ((_isStandalone && _isStandaloneVertexInput) || _entryPoints.Vertex?.Parameters.Contains(structName) == true)
        {
            _inAttributes.Add(attributeList);
            counter = ref _vertexInCounter;
        }
        else if (_entryPoints.Vertex?.ReturnType == structName)
        {
            counter = ref _varyngsCounter;
        }
        else if (_entryPoints.Fragment?.ReturnType == structName)
        {
            if (_outAttribute is not null)
                Report(WgslGeneratorRules.MultipleFragmentOutputsRule, node.GetLocation(), structName);
            _outAttribute ??= attributeList;
            counter = ref _targetCounter;
        }
        else
        {
            isStageIo = false;
        }

        var isVertexInput = _inAttributes.Contains(attributeList);
        var toStringParts = new List<string>();
        var bufferFields = new List<PackedVertexStruct.Field>();

        if (node.ParameterList is not null)
        {
            _writer.Indent++;
            var structLine = _sourceLine;
            foreach (var parameter in node.ParameterList.Parameters)
            {
                _sourceLine = LineOf(parameter);
                var fieldName = parameter.Identifier.Text.ToPascalCase();
                toStringParts.Add($"{fieldName}: {ToStringHole(fieldName, parameter.Type!)}");

                uint? location = null;
                bool buildIn = false;
                AttributeSyntax? formatAttribute = null;
                foreach (var attribute in parameter.AttributeLists.SelectMany(a => a.Attributes).ToList())
                {
                    var attributeType = GetAttributeType(attribute);
                    if (attributeType == AttributeType.Builtin)
                        buildIn = true;
                    if (attributeType == AttributeType.VertexFormat)
                    {
                        formatAttribute = attribute;
                    }
                    else if (attributeType != AttributeType.Location)
                    {
                        VisitAttributeTyped(attribute, attributeType);
                    }
                    else if (attribute.ArgumentList?.Arguments.First().Expression.ToString() is { } str
                             && uint.TryParse(str, out var loc))
                    {
                        location = loc;
                    }
                }

                var format = buildIn ? null : ResolveVertexFormat(parameter, formatAttribute, isVertexInput);
                if (format is not null)
                    bufferFields.Add(new PackedVertexStruct.Field(fieldName, parameter.Identifier.Text,
                        parameter.Type!.ToString(), formatAttribute is not null && format.IsPacked ? format : null));

                // add fields to struct; they keep the shader type because the shader code is type-checked against them
                fieldsImplementation = fieldsImplementation.AddMembers(FieldDeclaration(
                        VariableDeclaration(parameter.Type!)
                            .WithVariables(SingletonSeparatedList(
                                VariableDeclarator(Identifier(fieldName))
                                    .WithInitializer(EqualsValueClause(IdentifierName(parameter.Identifier.Text)
                                    ))))
                    )
                    .WithModifiers(TokenList(Token(SyntaxKind.PublicKeyword)))
                );
                // for vectors generate reinterpretcast using:
                // public unsafe ref Vector4 NormalVector => ref Unsafe.AsRef<Vector4>(Unsafe.AsPointer(ref Normal));
                if (parameter.Type is IdentifierNameSyntax { Identifier.Text: { Length: 4 } s } &&
                    s.StartsWith("vec") && s[3] is var vDim)
                {
                    fieldsImplementation = fieldsImplementation.AddMembers(PropertyDeclaration(
                            ParseTypeName($"Vector{vDim}"),
                            Identifier(fieldName + "Ref"))
                        .WithModifiers(TokenList(Token(SyntaxKind.PublicKeyword), Token(SyntaxKind.UnsafeKeyword),
                            Token(SyntaxKind.RefKeyword)))
                        .WithExpressionBody(ArrowExpressionClause(
                            ParseExpression($"ref Unsafe.AsRef<Vector{vDim}>(Unsafe.AsPointer(ref {fieldName}))")))
                        .WithSemicolonToken(Token(SyntaxKind.SemicolonToken))
                    );
                }
                else if (parameter.Type is IdentifierNameSyntax { Identifier.Text: { Length: 4 } m } &&
                         m.StartsWith("mat") && m[3] is var mDim)
                {
                    fieldsImplementation = fieldsImplementation.AddMembers(PropertyDeclaration(
                            ParseTypeName($"Matrix{mDim}x{mDim}"),
                            Identifier(fieldName + "Ref"))
                        .WithModifiers(TokenList(Token(SyntaxKind.PublicKeyword), Token(SyntaxKind.UnsafeKeyword),
                            Token(SyntaxKind.RefKeyword)))
                        .WithExpressionBody(ArrowExpressionClause(
                            ParseExpression(
                                $"ref Unsafe.AsRef<Matrix{mDim}x{mDim}>(Unsafe.AsPointer(ref {fieldName}))")))
                        .WithSemicolonToken(Token(SyntaxKind.SemicolonToken))
                    );
                }

                uint finLocation;
                if (location is null)
                {
                    finLocation = counter;
                }
                else
                {
                    finLocation = (uint)location;
                    if (counter < finLocation)
                        counter = finLocation;
                }

                var wgslType = _typemapper.Map(parameter.Type!);

                // builtin location is not allowed
                if (!buildIn && isStageIo)
                {
                    // WGSL only allows flat interpolation for integer varyings.
                    WriteLine(isVaryings && IsIntegral(wgslType)
                        ? $"@location({finLocation}) @interpolate(flat)"
                        : $"@location({finLocation})");
                    counter++;
                }
                else
                {
                    WriteLine();
                }

                WriteLine($"{fieldName}: {wgslType},");

                // Builtins (vertex_index, position, frag_depth, ...) are neither buffer attributes nor color targets.
                if (buildIn) continue;

                attributeList.Add(new VertexAttributeInfo
                {
                    Name = fieldName,
                    Location = finLocation,
                    TypeName = parameter.Type!.ToString(),
                    StructName = structName,
                    FormatName = format?.Name ?? string.Empty,
                });
            }

            _sourceLine = structLine;
            _writer.Indent--;
        }

        var toStringOverride =
            MethodDeclaration(ParseTypeName("string"), Identifier("ToString"))
                .WithModifiers(TokenList(Token(SyntaxKind.PublicKeyword), Token(SyntaxKind.OverrideKeyword),
                    Token(SyntaxKind.ReadOnlyKeyword)))
                .WithBody(Block(
                    ReturnStatement(
                        ParseExpression($"$\"{structName}({string.Join(", ", toStringParts)})\"")
                    )));
        fieldsImplementation = fieldsImplementation.AddMembers(toStringOverride);

        // With packed inputs, the shader-typed struct no longer matches the vertex buffer, so a nested Packed struct
        // describes the buffer and the vertex buffer layout is computed from it.
        if (bufferFields.Any(field => field.Format is not null))
        {
            fieldsImplementation = fieldsImplementation.AddMembers(
                ParseMemberDeclaration(PackedVertexStruct.Source(structName, bufferFields))!);
            foreach (var attribute in attributeList)
                attribute.LayoutTypeName = $"{structName}.{PackedVertexStruct.Name}";
        }

        _generatedStructs.Add(fieldsImplementation);
        WriteLine("}");
        WriteLine();
    }

    /// <summary>
    /// The interpolated-string text that prints one struct field. GlmSharp matrices and arrays have no useful
    /// <c>ToString</c>, so matrices print their fields column by column (fields, so a readonly member makes no copy)
    /// and arrays print their element type and length.
    /// </summary>
    private static string ToStringHole(string fieldName, TypeSyntax type)
    {
        if (type is IdentifierNameSyntax { Identifier.Text: ['m', 'a', 't', var dimChar] } && dimChar is >= '2' and <= '4')
        {
            var dim = dimChar - '0';
            var columns = Enumerable.Range(0, dim).Select(c =>
                "(" + string.Join(", ", Enumerable.Range(0, dim).Select(r => $"{{{fieldName}.m{c}{r}}}")) + ")");
            return "[" + string.Join("; ", columns) + "]";
        }

        if (type is ArrayTypeSyntax array)
            return $"{array.ElementType}[{{{fieldName}?.Length}}]";

        return $"{{{fieldName}}}";
    }

    /// <summary>
    /// The buffer format of a struct member: the <c>[VertexFormat]</c> argument when given, otherwise the 32-bit format
    /// of the shader type. Only vertex shader inputs come from vertex buffers; for other structs this returns null.
    /// </summary>
    private VertexFormatInfo? ResolveVertexFormat(ParameterSyntax parameter, AttributeSyntax? formatAttribute,
        bool isVertexInput)
    {
        var typeName = parameter.Type!.ToString();
        var parsed = VertexFormats.TryParseShaderType(typeName, out var kind, out var components);

        if (formatAttribute is null)
        {
            if (!isVertexInput) return null;
            if (parsed) return VertexFormats.Native(kind, components);
            Report(WgslGeneratorRules.UnsupportedVertexInputTypeRule, parameter.GetLocation(), typeName);
            return null;
        }

        if (!isVertexInput)
        {
            Report(WgslGeneratorRules.VertexFormatOutsideVertexInputRule, formatAttribute.GetLocation(),
                parameter.Identifier.Text);
            return null;
        }

        if (formatAttribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression is not MemberAccessExpressionSyntax
            { Name.Identifier.Text: var formatName } || !VertexFormats.TryGet(formatName, out var format))
        {
            Report(WgslGeneratorRules.UnknownVertexFormatRule, formatAttribute.GetLocation(),
                formatAttribute.ArgumentList?.ToString() ?? "()");
            return null;
        }

        if (!parsed || kind != format.Kind || components != format.Components)
        {
            Report(WgslGeneratorRules.VertexFormatMismatchRule, formatAttribute.GetLocation(), format.Name, typeName);
            return null;
        }

        return format;
    }

    public override void VisitFieldDeclaration(FieldDeclarationSyntax node)
    {
        var fieldName = node.Declaration.Variables.First().Identifier.Text;
        var typeName = node.Declaration.Type.ToString();

        uint groupId = 0;
        var bindingType = BindingType.Undefined;

        string? textureFormat = null;
        if (node.Declaration.Type is GenericNameSyntax
            {
                Identifier.Text: "texture_storage_2d" or "texture_storage_2d_array" or "texture_storage_3d",
                TypeArgumentList.Arguments: [IdentifierNameSyntax { Identifier.Text: var texel }, IdentifierNameSyntax { Identifier.Text: "write" }]
            } && StorageFormat(texel) is { } storageFormat)
        {
            (bindingType, textureFormat) = (BindingType.StorageTexture, storageFormat);
        }
        else if (typeName.Contains("texture_"))
        {
            bindingType = BindingType.Texture;

            // Float, UnfilterableFloat, Depth, Sint, Uint
            if (typeName.Contains("depth"))
            {
                textureFormat = "Depth";
            }
            else if (node.Declaration.Type is GenericNameSyntax { TypeArgumentList: { Arguments: var args } })
            {
                var typeSyntax = args.First();
                var typeInfo = _semanticModel.GetTypeInfo(typeSyntax);
                var typeSymbol = typeInfo.Type;

                if (typeSymbol != null)
                {
                    var fullTypeName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    textureFormat = fullTypeName switch
                    {
                        "System.Single" or "f32" or "float" => FloatSampleType(fieldName),
                        "System.UInt32" or "u32" or "uint" => "Uint",
                        "System.Int32" or "i32" or "int" => "Sint",
                        _ => textureFormat
                    };
                }
                else
                {
                    // Fallback to string-based approach if semantic analysis fails
                    var typeString = typeSyntax.ToString();
                    textureFormat = typeString switch
                    {
                        "f32" or "float" => FloatSampleType(fieldName),
                        "u32" or "uint" => "Uint",
                        "i32" or "int" => "Sint",
                        _ => textureFormat
                    };
                }
            }
            else
            {
                Report(WgslGeneratorRules.UnsupportedTextureFormatRule, node.GetLocation(), typeName);
            }
        }

        bool seenBindingId = false;
        foreach (var attribute in node.AttributeLists.SelectMany(a => a.Attributes).ToList())
        {
            var attributeType = GetAttributeType(attribute);
            VisitAttributeTyped(attribute, attributeType);

            if (attribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression is not { } expressionSyntax)
            {
                Report(WgslGeneratorRules.MissingAttributeArgumentRule, attribute.GetLocation(),
                    attribute.Name.ToString());
                continue;
            }

            switch (attributeType)
            {
                case AttributeType.BindingMode:
                    switch (expressionSyntax)
                    {
                        case null:
                            Report(WgslGeneratorRules.MissingAttributeArgumentRule, attribute.GetLocation(),
                                attribute.Name.ToString());
                            break;
                        case MemberAccessExpressionSyntax { Name.Identifier.Text: var bindType }:
                            if (!Enum.TryParse<BindingType>(bindType, out bindingType))
                            {
                                Report(WgslGeneratorRules.UnknownBindingTypeRule, attribute.GetLocation(), bindType);
                            }

                            if (typeName.Contains("sampler") &&
                                bindingType is not (BindingType.Filtering or BindingType.NonFiltering
                                    or BindingType.Comparison))
                            {
                                Report(WgslGeneratorRules.InvalidSamplerBindingModeRule, attribute.GetLocation());
                            }

                            break;
                        default:
                            Report(WgslGeneratorRules.UnexpectedAttributeArgumentSyntaxRule, attribute.GetLocation(),
                                expressionSyntax.ToString());
                            break;
                    }

                    break;
                case AttributeType.Group:
                    groupId = uint.Parse(expressionSyntax.ToString());
                    break;
                case AttributeType.Binding:
                    seenBindingId = true;
                    break;
            }
        }

        if (bindingType == BindingType.Undefined)
            bindingType = typeName.Contains("sampler") ? BindingType.Filtering : BindingType.Uniform;

        // Add to binding groups
        if (!_bindGroups.TryGetValue(groupId, out var bindGroup))
        {
            bindGroup = new BindGroupInfo { GroupId = groupId };
            _bindGroups[groupId] = bindGroup;
        }

        var bindingTypeName = _importedByName.TryGetValue(_typemapper.Map(node.Declaration.Type), out var importedStruct)
            ? importedStruct.QualifiedName
            : typeName;
        var bindingEntryInfo = new BindingEntryInfo
        {
            Binding = (uint)bindGroup.Entries.Count,
            Name = fieldName,
            TypeName = bindingTypeName,
            BindingType = bindingType,
            TextureFormat = textureFormat,
            IsRuntimeSized = IsRuntimeSized(node, typeName, importedStruct),
        };
        if (!seenBindingId)
        {
            WriteLine($"@binding({bindingEntryInfo.Binding})");
        }
        else
        {
            WriteLine();
        }

        bindGroup.Entries.Add(bindingEntryInfo);


        switch (bindingType)
        {
            case BindingType.Undefined:
                Report(WgslGeneratorRules.UndefinedBindingTypeRule, node.GetLocation(), fieldName);
                break;
            case BindingType.Uniform:
                Write("var<uniform> ");
                break;
            case BindingType.Storage:
                Write("var<storage, read_write> ");
                break;
            case BindingType.ReadOnlyStorage:
                Write("var<storage, read> ");
                break;
            case BindingType.Filtering:
            case BindingType.NonFiltering:
            case BindingType.Comparison:
            case BindingType.Texture:
            case BindingType.StorageTexture:
                Write("var ");
                break;
            default:
                Report(WgslGeneratorRules.InvalidBindingTypeEnumValueRule, node.GetLocation(), fieldName);
                break;
        }

        WriteLine(
            $"{node.Declaration.Variables.First().Identifier.Text}: {_typemapper.Map(node.Declaration.Type)};");
    }

    /// <summary>
    /// The sample type a float texture is bound with. One the shader only loads texels from is bound as unfilterable,
    /// which also takes the 32-bit float formats that samplers can't filter.
    /// </summary>
    private string FloatSampleType(string fieldName) =>
        IsUnfilterableTextureUse(_rootTypeSyntax, fieldName) ? "UnfilterableFloat" : "Float";

    private bool IsUnfilterableTextureUse(SyntaxNode scope, string identifier)
    {
        var uses = scope.DescendantNodes().OfType<ArgumentSyntax>()
            .Where(argument => argument.Expression is IdentifierNameSyntax { Identifier.Text: var name } && name == identifier)
            .ToList();
        return uses.Count > 0 && uses.All(IsUnfilterableArgument);
    }

    private bool IsUnfilterableArgument(ArgumentSyntax argument)
    {
        if (argument.Parent is not ArgumentListSyntax argList || argList.Parent is not InvocationExpressionSyntax invocation)
            return false;

        var callee = invocation.Expression.ToString();
        if (callee is "textureLoad" or "textureDimensions" or "textureNumLevels")
            return true;

        var argIndex = argList.Arguments.IndexOf(argument);
        if (invocation.Expression is MemberAccessExpressionSyntax member)
        {
            var helperName = member.Expression is IdentifierNameSyntax id ? id.Identifier.Text : member.Expression.ToString();
            var methodName = member.Name.Identifier.Text;
            return _imports.Any(imported => !imported.IsStruct &&
                                            imported.Name == helperName &&
                                            imported.UnfilterableTextureParams.Contains((methodName, argIndex)));
        }

        if (invocation.Expression is IdentifierNameSyntax direct)
        {
            var methodName = direct.Identifier.Text;
            return _imports.Any(imported => !imported.IsStruct &&
                                            imported.UnfilterableTextureParams.Contains((methodName, argIndex)));
        }

        return false;
    }

    /// <summary>The WebGPU texture format of a WGSL texel format; null for one BuiltIn doesn't declare.</summary>
    private static string? StorageFormat(string texel) => texel switch
    {
        "r32float" => "R32Float",
        "r32uint" => "R32Uint",
        "rg32uint" => "RG32Uint",
        "rgba8unorm" => "RGBA8Unorm",
        "rgba16float" => "RGBA16Float",
        "rgba32float" => "RGBA32Float",
        _ => null,
    };

    private static bool IsRuntimeSized(FieldDeclarationSyntax field, string typeName, WgslImportInfo? importedStruct) =>
        (importedStruct?.IsRuntimeSized ?? false) ||
        (field.Parent is TypeDeclarationSyntax shader &&
         shader.Members.OfType<StructDeclarationSyntax>()
             .Any(type => type.Identifier.Text == typeName &&
                          type.ParameterList?.Parameters.LastOrDefault()?.Type is ArrayTypeSyntax));

    public override void VisitAttribute(AttributeSyntax node) => VisitAttributeTyped(node, GetAttributeType(node));

    private AttributeType GetAttributeType(AttributeSyntax node)
    {
        Location location = node.GetLocation();
        if (Enum.TryParse(node.Name.ToString(), true, out AttributeType attributeType))
            return attributeType;
        Report(WgslGeneratorRules.UnknownAttributeNameRule, location, node.Name.ToString());
        return default;
    }

    private void VisitAttributeTyped(AttributeSyntax node, AttributeType type)
    {
        switch (type)
        {
            case AttributeType.Builtin:
                var builtinName = node.ArgumentList?.Arguments.First().Expression.ToString().Trim('"');
                Write($"@builtin({builtinName}) ");
                break;

            case AttributeType.Location:
                var location = node.ArgumentList?.Arguments.First().Expression.ToString();
                Write($"@location({location}) ");

                // Store the location for later vertex attribute generation
                // (will be associated with the parameter or field in the parent method)
                break;

            case AttributeType.VertexShader:
                Write("@vertex ");
                break;

            case AttributeType.FragmentShader:
                Write("@fragment ");
                break;

            case AttributeType.ComputeShader:
                Write("@compute ");
                break;

            case AttributeType.WorkgroupSize:
                Write($"@workgroup_size{node.ArgumentList} ");
                break;

            case AttributeType.Group:
                Write($"@group{node.ArgumentList} ");
                break;

            case AttributeType.Binding:
                Write($"@binding{node.ArgumentList} ");
                break;

            case AttributeType.BindingMode:
                // Special case for var<access flags>
                break;

            case AttributeType.VertexFormat:
                // Describes the vertex buffer, not the shader; read in VisitStructDeclaration.
                break;

            default:
                Report(WgslGeneratorRules.UnsupportedAttributeRule, node.GetLocation(), type.ToString());
                break;
        }
    }

    public override void VisitMethodDeclaration(MethodDeclarationSyntax node)
    {
        var name = node.Identifier.Text;
        _typemapper.KnownMethods.Add(name);
        var attributes = node.AttributeLists.SelectMany(a => a.Attributes).ToList();
        foreach (var attribute in attributes)
        {
            VisitAttribute(attribute);
        }

        if (attributes.Any())
            WriteLine();

        var returnType = _typemapper.Map(node.ReturnType);
        Write($"fn {name}(");
        _writer.Indent += 1;
        foreach (var parameter in node.ParameterList.Parameters)
        {
            Visit(parameter);
            if (parameter != node.ParameterList.Parameters.Last())
                WriteLine(", ");
            else if (node.ParameterList.Parameters.Count > 1) WriteLine();
        }

        _writer.Indent -= 1;
        Write(")");
        if (returnType != "void")
        {
            var location = "";

            // patching to add location to known types, user types are not our responsibility
            if ((name == _entryPoints.Vertex?.EntryPoint || name == _entryPoints.Fragment?.EntryPoint ||
                 name == _entryPoints.Compute?.EntryPoint)
                && _typemapper.KnownTypes.Contains(returnType))
                location = "@location(0) ";

            Write($" -> {location}{returnType}");
        }

        Write(" ");
        EnsureBlockStatement(node.Body);
        WriteLine();
    }

    public override void VisitParameter(ParameterSyntax node)
    {
        var attributes = node.AttributeLists.SelectMany(a => a.Attributes);
        foreach (var attribute in attributes)
        {
            Visit(attribute);
        }

        if (node.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.RefKeyword) || modifier.IsKind(SyntaxKind.OutKeyword)))
            Report(WgslGeneratorRules.ReferenceParameterRule, node.GetLocation(), node.Identifier.Text);

        Write($"{node.Identifier.Text}: {_typemapper.Map(node.Type!)}");
    }

    public override void VisitBlock(BlockSyntax node)
    {
        WriteLine("{");
        _writer.Indent++;
        foreach (var statement in node.Statements)
        {
            Visit(statement);
        }

        _writer.Indent--;
        WriteLine("}");
    }

    /// <summary>What an assignment to one of its parts changes: <c>a</c> for <c>a.B[1].C</c>.</summary>
    private static ExpressionSyntax AssignedVariable(ExpressionSyntax target) => target switch
    {
        ElementAccessExpressionSyntax element => AssignedVariable(element.Expression),
        MemberAccessExpressionSyntax member => AssignedVariable(member.Expression),
        _ => target,
    };

    public override void VisitLocalDeclarationStatement(LocalDeclarationStatementSyntax node)
    {
        // find if the variable is updated later
        var variable = node.Declaration.Variables.First();
        var variableName = variable.Identifier.Text;

        var updated = node.Parent!.DescendantNodes().OfType<AssignmentExpressionSyntax>()
            .Any(a => AssignedVariable(a.Left).ToString() == variableName);

        // ((IdentifierNameSyntax)((InvocationExpressionSyntax)variable.Initializer.Value).Expression).Identifier.Text
        updated |= variable.Initializer is
            { Value: InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "array" } } };

        Write(updated ? "var " : "let ");
        Write($"{variable.Identifier.Text}");
        if (variable.Initializer is not null)
        {
            Write(" = ");
            Visit(variable.Initializer.Value);
        }
        else
        {
            Write(": ");
            Write(_typemapper.Map(node.Declaration.Type));
        }

        WriteLine(";");
    }

    public override void VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
    {
        var type = _typemapper.Map(node.Type);
        Write($"{type}(");

        if (node.ArgumentList is not null)
        {
            for (var index = 0; index < node.ArgumentList.Arguments.Count; index++)
            {
                var argument = node.ArgumentList.Arguments[index];
                Visit(argument.Expression);
                if (index < node.ArgumentList.Arguments.Count - 1)
                    Write(", ");
            }
        }

        Write(")");
    }

    public override void VisitPrefixUnaryExpression(PrefixUnaryExpressionSyntax node)
    {
        Write(' ');
        Write(node.OperatorToken.Text);
        Visit(node.Operand);
    }

    public override void VisitLiteralExpression(LiteralExpressionSyntax node)
    {
        Write(node.Token.Text);
    }

    public override void VisitImplicitArrayCreationExpression(ImplicitArrayCreationExpressionSyntax node)
    {
        // becomes array(...)
        Write("array(");
        for (var index = 0; index < node.Initializer.Expressions.Count; index++)
        {
            var expression = node.Initializer.Expressions[index];
            Visit(expression);
            if (index < node.Initializer.Expressions.Count - 1)
                Write(", ");
        }

        Write(")");
    }

    public override void VisitReturnStatement(ReturnStatementSyntax node)
    {
        if (node.Expression is ConditionalExpressionSyntax conditional)
        {
            Write("if (");
            Visit(conditional.Condition);
            Write(") { return ");
            Visit(conditional.WhenTrue);
            WriteLine("; } else { return ");
            Visit(conditional.WhenFalse);
            WriteLine("; }");
        }
        else if (node.Expression is null)
        {
            Report(WgslGeneratorRules.EmptyReturnStatementRule, node.GetLocation());
            WriteLine("return;");
        }
        else
        {
            Write("return ");
            Visit(node.Expression);
            WriteLine(";");
        }
    }

    public override void VisitIdentifierName(IdentifierNameSyntax node)
    {
        Write(node.Identifier.Text);
    }

    public override void VisitElementAccessExpression(ElementAccessExpressionSyntax node)
    {
        Write($"{node.Expression}[");
        Visit(node.ArgumentList.Arguments.First().Expression);
        Write("]");
    }

    public override void VisitBinaryExpression(BinaryExpressionSyntax node)
    {
        Visit(node.Left);
        Write(' ');
        Write(node.OperatorToken.Text);
        Write(' ');
        // C# shifts by an int and WGSL by a u32, so a cast to int there only satisfies C#.
        Visit(node.OperatorToken.Kind() is SyntaxKind.LessThanLessThanToken or SyntaxKind.GreaterThanGreaterThanToken &&
              node.Right is CastExpressionSyntax { Type: var type, Expression: var shift } && type.ToString() is "i32" or "int"
            ? shift
            : node.Right);
    }


    public override void VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
    {
        Visit(node.Expression);
        Write($".{node.Name.Identifier.Text}");
    }

    public override void VisitInvocationExpression(InvocationExpressionSyntax node)
    {
        if (node.Expression is MemberAccessExpressionSyntax access)
        {
            if (access.Name.Identifier.Text == "_raw")
            {
                Write(access.Expression.ToString().Trim('"'));
                return;
            }

            if (ResolveMethodSymbol(access) is { } accessMethod &&
                accessMethod.ContainingType is { } accessOwner &&
                WgslImportInfo.HasAttribute(accessOwner, WgslImportInfo.GenerateWgslAttribute))
            {
                EmitWgslHelperCall(node, accessMethod);
            }

            return;
        }

        ISymbol? symbol = default;

        SyntaxToken identifierIdentifier;
        switch (node.Expression)
        {
            case GenericNameSyntax genericNameSyntax:
                identifierIdentifier = genericNameSyntax.Identifier;
                break;
            case IdentifierNameSyntax identifier:
                identifierIdentifier = identifier.Identifier;
                // get type the identifier refers was on
                symbol = ResolveMethodSymbol(identifier) ?? _semanticModel.GetSymbolInfo(identifier).Symbol;
                break;
            default:
                Report(WgslGeneratorRules.UnsupportedInvocationExpressionRule, node.GetLocation(),
                    node.Expression.GetType().Name);
                return;
        }

        if (symbol is IMethodSymbol importedMethod &&
            importedMethod.ContainingType is { } owner &&
            !SymbolEqualityComparer.Default.Equals(owner, _currentTypeSymbol) &&
            WgslImportInfo.HasAttribute(owner, WgslImportInfo.GenerateWgslAttribute))
        {
            EmitWgslHelperCall(node, importedMethod);
            return;
        }

        var methodName = identifierIdentifier.Text;
        if (methodName == "discard")
        {
            Write("discard");
            return;
        }

        if (!_typemapper.KnownMethods.Contains(methodName))
        {
            if (char.IsUpper(methodName[0]))
            {
                var originalMethodName = methodName;
                methodName = string.Concat(char.ToLower(methodName[0]), methodName.Substring(1));
                Report(WgslGeneratorRules.MethodNameCasingChangedRule, node.GetLocation(), originalMethodName,
                    methodName);
            }

            if (!_typemapper.KnownMethods.Contains(methodName))
            {
                if (symbol is { ContainingType.Name: var containingType })
                    switch (containingType)
                    {
                        case "BuiltIn":
                            // this is a built-in method, so we can use it
                            _typemapper.KnownMethods.Add(methodName);
                            break;
                        case "Math":
                            Report(WgslGeneratorRules.MethodCallNotValidatedRule, node.GetLocation(),
                                "Math", methodName);
                            break;
                        case "Glm":
                            Report(WgslGeneratorRules.MethodCallNotValidatedRule, node.GetLocation(),
                                "Glm", methodName);
                            methodName = methodName switch
                            {
                                "normalized" => "normalize",
                                _ => methodName,
                            };
                            break;
                        default:
                            Report(WgslGeneratorRules.UnknownMethodCallRule, node.GetLocation(), methodName);
                            break;
                    }
            }
            else
            {
                Report(WgslGeneratorRules.UnknownMethodCallRule, node.GetLocation(), methodName);
            }
        }

        Write(methodName);
        // The only function whose result type doesn't follow from its arguments.
        if (methodName == "bitcast" && node.Expression is GenericNameSyntax { TypeArgumentList.Arguments: [var target, ..] })
            Write($"<{_typemapper.Map(target)}>");

        Write("(");
        for (var index = 0;
             index < node.ArgumentList.Arguments.Count;
             index++)
        {
            var argument = node.ArgumentList.Arguments[index];
            if (argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword)) Write("&");
            Visit(argument.Expression);
            if (index < node.ArgumentList.Arguments.Count - 1)
                Write(", ");
        }

        Write(")");
    }

    private IMethodSymbol? ResolveMethodSymbol(ExpressionSyntax expression)
    {
        var info = _semanticModel.GetSymbolInfo(expression);
        if (info.Symbol is IMethodSymbol method) return method;
        // Generated struct fields (e.g. ub.Distance) don't exist yet during generation, leaving matches in CandidateSymbols.
        if (info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault() is { } candidate) return candidate;
        if (expression is MemberAccessExpressionSyntax access &&
            _semanticModel.GetSymbolInfo(access.Expression).Symbol is INamedTypeSymbol targetType)
        {
            return targetType.GetMembers(access.Name.Identifier.Text).OfType<IMethodSymbol>().FirstOrDefault();
        }

        return null;
    }

    private void EmitWgslHelperCall(InvocationExpressionSyntax node, IMethodSymbol methodSymbol)
    {
        var owner = methodSymbol.ContainingType;
        if (_isStandalone)
        {
            if (!SymbolEqualityComparer.Default.Equals(owner, _currentTypeSymbol))
            {
                Report(WgslGeneratorRules.CrossHelperCallNotAllowedRule, node.GetLocation(),
                    _rootTypeSyntax.Identifier.Text, owner.Name);
            }
        }
        else if (!_importedQualified.Contains(WgslImportInfo.FullName(owner)))
        {
            Report(WgslGeneratorRules.MissingImportRule, node.GetLocation(),
                _rootTypeSyntax.Identifier.Text, owner.Name);
        }

        Write(methodSymbol.Name);
        Write("(");
        for (var index = 0; index < node.ArgumentList.Arguments.Count; index++)
        {
            var argument = node.ArgumentList.Arguments[index];
            if (argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword)) Write("&");
            Visit(argument.Expression);
            if (index < node.ArgumentList.Arguments.Count - 1)
                Write(", ");
        }

        Write(")");
    }

    public override void VisitCastExpression(CastExpressionSyntax node)
    {
        Write($"({_typemapper.Map(node.Type)})(");
        Visit(node.Expression);
        Write(")");
    }

    public override void VisitForStatement(ForStatementSyntax node)
    {
        Write($"for ({node.Declaration}; {node.Condition}; {node.Incrementors})");
        EnsureBlockStatement(node.Statement);
    }

    public override void VisitVariableDeclaration(VariableDeclarationSyntax node)
    {
        Report(WgslGeneratorRules.IncompleteVariableDeclarationHandlingRule, node.GetLocation());
        Write(node.ToString());
    }

    public override void VisitIfStatement(IfStatementSyntax node)
    {
        Write("if (");
        Visit(node.Condition);
        Write(")");
        EnsureBlockStatement(node.Statement);
        if (node.Else is not null)
        {
            Write("else ");
            EnsureBlockStatement(node.Else.Statement);
        }
    }

    public override void VisitContinueStatement(ContinueStatementSyntax node)
    {
        WriteLine("continue;");
    }

    public override void VisitExpressionStatement(ExpressionStatementSyntax node)
    {
        Visit(node.Expression);
        WriteLine(";");
    }

    public override void VisitAssignmentExpression(AssignmentExpressionSyntax node)
    {
        Visit(node.Left);
        Write(' ');
        Write(node.OperatorToken.Text);
        Write(' ');
        Visit(node.Right);
    }

    public override void VisitConditionalExpression(ConditionalExpressionSyntax node)
    {
        // WGSL has no conditional operator. select evaluates both sides, which is fine for shader expressions, and takes
        // only scalars and vectors; `return c ? a : b` becomes an if instead (VisitReturnStatement), so any type works there.
        Write("select(");
        Visit(node.WhenFalse);
        Write(", ");
        Visit(node.WhenTrue);
        Write(", ");
        Visit(node.Condition);
        Write(")");
    }

    public override void VisitParenthesizedExpression(ParenthesizedExpressionSyntax node)
    {
        Write("(");
        Visit(node.Expression);
        Write(")");
    }

    public override void VisitEmptyStatement(EmptyStatementSyntax node)
    {
        // Empty statement, do nothing
    }

    #endregion

    public void EnsureBlockStatement(StatementSyntax? syntax)
    {
        if (syntax is BlockSyntax block)
        {
            VisitBlock(block);
        }
        else if (syntax is not null)
        {
            // Not VisitBlock(Block(syntax)): that block would be a new syntax tree, which the semantic model rejects.
            WriteLine("{");
            _writer.Indent++;
            Visit(syntax);
            _writer.Indent--;
            WriteLine("}");
        }
        else
        {
            Write("{ }");
        }
    }
}
