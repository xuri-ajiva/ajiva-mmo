using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Engine.Generators.Core.Network;

/// <summary>
/// Generates, for every interface marked with <c>[RpcSystem]</c>:
/// <list type="bullet">
/// <item>a descriptor (hash, dispatch, debug decoding) registered through a module initializer,</item>
/// <item>a proxy that serializes calls and sends them over the connection the proxy was created for,</item>
/// <item>an <c>Add{Name}Proxy()</c> service-collection extension that marks the system as callable.</item>
/// </list>
/// Nothing is generated into the interface itself, so one class can implement several RPC systems.
/// </summary>
[Generator]
public class RpcSourceGenerator : IIncrementalGenerator
{
    private const string RpcSystemAttributeMetadataName = "Engine.Common.Core.Networking.Rpc.RpcSystemAttribute";
    private const string IRpcSystemName = "Engine.Common.Core.Networking.Rpc.IRpcSystem";
    private const string IRpcContextName = "Engine.Common.Core.Networking.Rpc.IRpcContext";

    private const string Rpc = "global::Engine.Common.Core.Networking.Rpc";
    private const string MemoryPack = "global::MemoryPack";
    // Short form on purpose: the interception generator matches this attribute by its syntax name.
    private const string CompilerGenerated = "[CompilerGenerated]";

    private static readonly SymbolDisplayFormat CodeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private static readonly SymbolDisplayFormat HashFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    private static readonly SymbolDisplayFormat DebugFormat = SymbolDisplayFormat.MinimallyQualifiedFormat;

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var systems = context.SyntaxProvider.ForAttributeWithMetadataName(
                RpcSystemAttributeMetadataName,
                static (node, _) => node is Microsoft.CodeAnalysis.CSharp.Syntax.InterfaceDeclarationSyntax,
                static (ctx, ct) => BuildModel(ctx, ct))
            .Where(static m => m is not null)
            .Select(static (m, _) => m!);

        context.RegisterSourceOutput(systems, static (spc, model) => Emit(spc, model));
        context.RegisterSourceOutput(systems.Collect(), static (spc, models) => ReportDuplicates(spc, models));
    }

    #region Model building

    private static RpcSystemModel? BuildModel(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol || symbol.TypeKind != TypeKind.Interface)
            return null;

        var location = symbol.Locations.FirstOrDefault();
        var diagnostics = new List<DiagnosticInfo>();
        var attribute = ctx.Attributes[0];

        string rpcName = symbol.Name;
        var version = 0;
        if (attribute.ConstructorArguments.Length < 2
            || attribute.ConstructorArguments[0].Value is not string attributeName
            || string.IsNullOrWhiteSpace(attributeName)
            || attribute.ConstructorArguments[1].Value is not int ver)
        {
            diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.UnexpectedAttributeError, location,
                symbol.Name, "expected [RpcSystem(\"non-empty name\", version)]"));
        }
        else
        {
            rpcName = attributeName;
            version = ver;
        }

        var (maxPayloadBytes, sendBufferBytes) = ReadLimits(attribute, symbol.Name, location, diagnostics);
        var dispatch = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Dispatch").Value.Value is int mode ? mode : 0;

        if (!symbol.AllInterfaces.Any(i => i.ToDisplayString() == IRpcSystemName))
            diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.MustImplementIRpcSystemRule, location, symbol.Name));

        if (symbol.IsGenericType || ContainingTypes(symbol).Any(t => t.IsGenericType))
            diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.UnsupportedInterfaceShapeRule, location,
                symbol.Name, "generic interfaces (or interfaces nested in generic types) are not supported"));

        var isPublic = true;
        foreach (var t in ContainingTypes(symbol).Prepend(symbol))
        {
            switch (t.DeclaredAccessibility)
            {
                case Accessibility.Public:
                    break;
                case Accessibility.Internal:
                    isPublic = false;
                    break;
                default:
                    diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.UnsupportedInterfaceShapeRule, location,
                        symbol.Name, "the interface and all containing types must be public or internal"));
                    isPublic = false;
                    break;
            }
        }

        foreach (var baseInterface in symbol.AllInterfaces)
        {
            if (baseInterface.ToDisplayString() == IRpcSystemName) continue;
            if (baseInterface.GetMembers().Any(m => m.IsAbstract))
            {
                diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.UnsupportedInterfaceShapeRule, location,
                    symbol.Name, $"it inherits members from '{baseInterface.ToDisplayString()}'; declare RPC methods directly on the [RpcSystem] interface"));
            }
        }

        // Collect RPC methods in a stable order (file, then position) so ids and hashes do not depend on
        // the order the compiler happens to see partial declarations in.
        var rpcMethods = new List<IMethodSymbol>();
        foreach (var member in symbol.GetMembers())
        {
            ct.ThrowIfCancellationRequested();
            switch (member)
            {
                case IMethodSymbol { MethodKind: MethodKind.Ordinary } method:
                    if (method.IsStatic || !method.IsAbstract) continue; // helpers with bodies are allowed
                    rpcMethods.Add(method);
                    break;
                case IMethodSymbol:
                    break; // accessors etc. are reported through their property/event
                case IPropertySymbol { IsAbstract: true } property:
                    diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.UnsupportedMemberRule,
                        property.Locations.FirstOrDefault(), symbol.Name, "property", property.Name));
                    break;
                case IEventSymbol { IsAbstract: true } @event:
                    diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.UnsupportedMemberRule,
                        @event.Locations.FirstOrDefault(), symbol.Name, "event", @event.Name));
                    break;
            }
        }

        rpcMethods.Sort(static (a, b) =>
        {
            var la = a.Locations.FirstOrDefault();
            var lb = b.Locations.FirstOrDefault();
            var file = string.CompareOrdinal(la?.SourceTree?.FilePath, lb?.SourceTree?.FilePath);
            return file != 0 ? file : (la?.SourceSpan.Start ?? 0).CompareTo(lb?.SourceSpan.Start ?? 0);
        });

        if (rpcMethods.Count == 0)
            diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.NoMethodsWarning, location, symbol.Name));
        if (rpcMethods.Count > byte.MaxValue)
            diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.TooManyMethodsRule, location, symbol.Name,
                rpcMethods.Count.ToString()));

        var methods = new List<RpcMethodModel>();
        var memoryPackTypes = new SortedSet<string>(StringComparer.Ordinal);
        var visitedTypes = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var compilationAssembly = ctx.SemanticModel.Compilation.Assembly;
        var hash = new StringBuilder();
        hash.Append(rpcName).Append("_v").Append(version);

        ushort methodId = 0;
        foreach (var method in rpcMethods)
        {
            methodId++;
            var methodLocation = method.Locations.FirstOrDefault();

            if (!method.ReturnsVoid)
                diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.InvalidReturnTypeRule, methodLocation,
                    method.Name, method.ReturnType.ToDisplayString()));
            if (method.IsGenericMethod)
                diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.GenericMethodRule, methodLocation, method.Name));

            var parameters = new List<RpcParameterModel>();
            var nullableCount = 0;
            hash.Append('+').Append(method.Name).Append('(');
            var firstWireParam = true;

            foreach (var parameter in method.Parameters)
            {
                var paramLocation = parameter.Locations.FirstOrDefault() ?? methodLocation;
                if (parameter.RefKind != RefKind.None || parameter.IsParams)
                {
                    diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.UnsupportedParameterModifierRule,
                        paramLocation, method.Name, parameter.Name,
                        parameter.IsParams ? "params" : parameter.RefKind.ToString().ToLowerInvariant()));
                }

                var declaredType = parameter.Type.ToDisplayString(CodeFormat);
                var name = EscapeIdentifier(parameter.Name);

                if (parameter.Type.ToDisplayString() == IRpcContextName)
                {
                    diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.ContextParameterRule, paramLocation,
                        method.Name, parameter.Name));
                    continue;
                }

                if (parameter.Type is INamedTypeSymbol { IsGenericType: true } spanType &&
                    spanType.OriginalDefinition.ToDisplayString() == "System.Span<T>")
                {
                    diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.MutableSpanWarning, paramLocation,
                        method.Name, parameter.Name));
                }

                if (!firstWireParam) hash.Append(',');
                firstWireParam = false;
                hash.Append(parameter.Type.ToDisplayString(HashFormat));

                var isNullable = IsNullableValueType(parameter.Type, out var underlying);
                var wireType = isNullable ? underlying! : parameter.Type;
                if (isNullable) nullableCount++;

                var codec = Classify(wireType, parameter.NullableAnnotation == NullableAnnotation.Annotated);
                if (codec.Error is not null)
                {
                    diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.UnsupportedParameterTypeRule,
                        paramLocation, method.Name, parameter.Name, parameter.Type.ToDisplayString(), codec.Error));
                    continue;
                }

                if (codec.NotPackableType is not null)
                {
                    diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.NotMemoryPackableWarning,
                        paramLocation, method.Name, parameter.Name, codec.NotPackableType));
                }
                else
                {
                    CollectMemoryPackTypes(parameter.Type, compilationAssembly, visitedTypes, memoryPackTypes);
                }

                parameters.Add(new RpcParameterModel(name, declaredType, isNullable, codec.WriteFormat,
                    codec.ReadExpression, codec.ViewReadExpression));
            }

            hash.Append(')');

            if (nullableCount > 64)
                diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.TooManyNullableParametersRule,
                    methodLocation, method.Name, nullableCount.ToString()));

            var debugSignature = $"{method.Name}({string.Join(", ", method.Parameters.Select(p => $"{p.Type.ToDisplayString(DebugFormat)} {p.Name}"))})";
            methods.Add(new RpcMethodModel(EscapeIdentifier(method.Name), methodId, debugSignature,
                parameters.ToEquatableArray()));
        }

        var fullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var baseName = string.Concat(ContainingTypes(symbol).Reverse().Select(t => t.Name)) + TrimInterfacePrefix(symbol.Name);
        var ns = symbol.ContainingNamespace.IsGlobalNamespace ? null : symbol.ContainingNamespace.ToDisplayString();
        var hintName = fullName.Replace("global::", "").Replace('<', '_').Replace('>', '_') + ".Rpc.g.cs";

        var signature = hash.ToString();
        return new RpcSystemModel(ns, fullName, baseName, rpcName, version, signature, SystemIdOf(signature), isPublic,
            maxPayloadBytes, sendBufferBytes, dispatch, hintName, methods.ToEquatableArray(), memoryPackTypes.ToEquatableArray(),
            diagnostics.ToEquatableArray(), LocationInfo.From(location));
    }

    /// <summary>
    /// Collects every non-primitive type reachable from an RPC parameter that MemoryPack resolves through
    /// <c>MemoryPackFormatterProvider</c>, including array forms, so the module initializer can register them on one
    /// thread before any connection opens.
    /// </summary>
    private static void CollectMemoryPackTypes(ITypeSymbol type, IAssemblySymbol currentAssembly,
        HashSet<ITypeSymbol> visited, SortedSet<string> result)
    {
        var clean = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        if (!visited.Add(clean))
            return;

        if (clean.TypeKind is TypeKind.Error or TypeKind.TypeParameter or TypeKind.Pointer or TypeKind.FunctionPointer or TypeKind.Delegate)
            return;

        if (IsNullableValueType(clean, out var underlying))
        {
            if (IsAccessible(clean, currentAssembly) && !underlying!.IsUnmanagedType)
                result.Add(clean.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            CollectMemoryPackTypes(underlying!, currentAssembly, visited, result);
            return;
        }

        if (clean is IArrayTypeSymbol array)
        {
            if (array.Rank == 1 && IsAccessible(array, currentAssembly) && ValidateSerializable(array.ElementType, out var np) is null && np is null)
                result.Add(array.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            CollectMemoryPackTypes(array.ElementType, currentAssembly, visited, result);
            return;
        }

        if (clean is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } spanLike)
        {
            var def = spanLike.OriginalDefinition.ToDisplayString();
            if (def is "System.Span<T>" or "System.ReadOnlySpan<T>" or "System.Memory<T>" or "System.ReadOnlyMemory<T>")
            {
                var elem = spanLike.TypeArguments[0].WithNullableAnnotation(NullableAnnotation.NotAnnotated);
                if (IsAccessible(elem, currentAssembly) && ValidateSerializable(elem, out var np) is null && np is null)
                {
                    if (!elem.IsUnmanagedType)
                        result.Add(elem.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "[]");
                    if (def is "System.Memory<T>" or "System.ReadOnlyMemory<T>" && IsAccessible(spanLike, currentAssembly))
                        result.Add(spanLike.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
                }

                CollectMemoryPackTypes(elem, currentAssembly, visited, result);
                return;
            }
        }

        if (clean.IsRefLikeType || clean.SpecialType == SpecialType.System_String || clean.TypeKind == TypeKind.Enum)
            return;

        if (clean is not INamedTypeSymbol named)
            return;

        var isPackable = HasAttribute(named, "MemoryPack.MemoryPackableAttribute");
        var isUnion = HasAttribute(named, "MemoryPack.MemoryPackUnionAttribute");

        if (named.IsUnmanagedType && !isPackable && !isUnion)
            return;

        if (IsAccessible(named, currentAssembly) && ValidateSerializable(named, out var notPackable) is null && notPackable is null)
        {
            var full = named.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            result.Add(full);
            if (isPackable || isUnion)
                result.Add(full + "[]");
        }

        if (named.IsGenericType)
        {
            foreach (var arg in named.TypeArguments)
                CollectMemoryPackTypes(arg, currentAssembly, visited, result);
        }

        if (isUnion)
        {
            foreach (var attr in named.GetAttributes())
            {
                if (attr.AttributeClass?.ToDisplayString() == "MemoryPack.MemoryPackUnionAttribute"
                    && attr.ConstructorArguments.Length >= 2
                    && attr.ConstructorArguments[1].Value is ITypeSymbol unionTarget)
                {
                    CollectMemoryPackTypes(unionTarget, currentAssembly, visited, result);
                }
            }
        }

        if (isPackable)
        {
            for (var current = named; current is not null && current.SpecialType != SpecialType.System_Object && current.SpecialType != SpecialType.System_ValueType; current = current.BaseType)
            {
                foreach (var member in current.GetMembers())
                {
                    if (member.IsStatic || member.IsImplicitlyDeclared) continue;
                    if (member.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "MemoryPack.MemoryPackIgnoreAttribute"))
                        continue;

                    switch (member)
                    {
                        case IPropertySymbol { IsIndexer: false, GetMethod: not null } prop:
                            CollectMemoryPackTypes(prop.Type, currentAssembly, visited, result);
                            break;
                        case IFieldSymbol { IsConst: false } field:
                            CollectMemoryPackTypes(field.Type, currentAssembly, visited, result);
                            break;
                    }
                }
            }
        }
    }

    private static bool IsAccessible(ITypeSymbol type, IAssemblySymbol currentAssembly)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                return IsAccessible(array.ElementType, currentAssembly);
            case INamedTypeSymbol named:
                if (named.IsRefLikeType) return false;
                for (var t = named; t is not null; t = t.ContainingType)
                {
                    var ok = t.DeclaredAccessibility == Accessibility.Public
                        || (t.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal
                            && SymbolEqualityComparer.Default.Equals(t.ContainingAssembly, currentAssembly));
                    if (!ok) return false;
                }

                foreach (var arg in named.TypeArguments)
                    if (!IsAccessible(arg, currentAssembly))
                        return false;

                return true;
            default:
                return false;
        }
    }

    // Must match Engine.Common.Core.Networking.Rpc.RpcLimits and the MessageHeader size.
    private const int DefaultMaxPayloadBytes = 64 * 1024 * 1024;
    private const int MaxPayloadBytesCap = 1024 * 1024 * 1024;
    private const int MessageHeaderSize = 6;

    /// <summary>Reads <c>MaxPayloadBytes</c> and <c>SendBufferBytes</c>; 0 for each one not given.</summary>
    private static (int MaxPayloadBytes, long SendBufferBytes) ReadLimits(AttributeData attribute, string typeName,
        Location? location, List<DiagnosticInfo> diagnostics)
    {
        var maxPayloadBytes = 0;
        long sendBufferBytes = 0;
        foreach (var argument in attribute.NamedArguments)
        {
            switch (argument.Key)
            {
                case "MaxPayloadBytes" when argument.Value.Value is int value:
                    maxPayloadBytes = value;
                    break;
                case "SendBufferBytes" when argument.Value.Value is long value:
                    sendBufferBytes = value;
                    break;
            }
        }

        if (maxPayloadBytes is < 0 or > MaxPayloadBytesCap)
            diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.UnexpectedAttributeError, location, typeName,
                $"MaxPayloadBytes must be 1 to {MaxPayloadBytesCap} (or 0 for the default), not {maxPayloadBytes}"));

        if (sendBufferBytes < 0)
            diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.UnexpectedAttributeError, location, typeName,
                $"SendBufferBytes must not be negative, not {sendBufferBytes}"));

        var effectivePayload = maxPayloadBytes == 0 ? DefaultMaxPayloadBytes : maxPayloadBytes;
        if (sendBufferBytes == 0 && effectivePayload > DefaultMaxPayloadBytes)
            diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.UnexpectedAttributeError, location, typeName,
                "MaxPayloadBytes above the default needs its own SendBufferBytes"));
        else if (sendBufferBytes > 0 && sendBufferBytes < (long)effectivePayload + MessageHeaderSize)
            diagnostics.Add(DiagnosticInfo.Create(RpcGeneratorRules.UnexpectedAttributeError, location, typeName,
                $"SendBufferBytes ({sendBufferBytes}) must fit one maximum-size message ({effectivePayload} bytes plus a {MessageHeaderSize} byte header)"));

        return (maxPayloadBytes, sendBufferBytes);
    }

    /// <summary>SHA-256 of the signature folded to 64 bits; the same function as <c>RpcSystemId.FromSignature</c>.</summary>
    internal static ulong SystemIdOf(string signature)
    {
        byte[] hash;
        using (var sha = SHA256.Create())
            hash = sha.ComputeHash(Encoding.UTF8.GetBytes(signature));

        ulong id = 0;
        for (var word = 0; word < 4; word++)
        {
            ulong value = 0;
            for (var i = 7; i >= 0; i--)
                value = (value << 8) | hash[word * 8 + i];
            id ^= value;
        }

        return id;
    }

    private static IEnumerable<INamedTypeSymbol> ContainingTypes(INamedTypeSymbol symbol)
    {
        for (var t = symbol.ContainingType; t is not null; t = t.ContainingType)
            yield return t;
    }

    private static string TrimInterfacePrefix(string name)
        => name.Length > 1 && name[0] == 'I' && char.IsUpper(name[1]) ? name.Substring(1) : name;

    private static string EscapeIdentifier(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static bool IsNullableValueType(ITypeSymbol type, out ITypeSymbol? underlying)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } named)
        {
            underlying = named.TypeArguments[0];
            return true;
        }

        underlying = null;
        return false;
    }

    private readonly record struct Codec(string WriteFormat, string ReadExpression, string? Error, string? NotPackableType,
        string? ViewReadExpression = null)
    {
        public static Codec Fail(string error) => new("", "", error, null);
    }

    /// <summary>Picks the wire encoding for a (non-nullable-value-type) parameter type.</summary>
    private static Codec Classify(ITypeSymbol type, bool annotatedNullable)
    {
        var bang = annotatedNullable ? "" : "!";
        var typeName = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(CodeFormat);

        if (ValidateSerializable(type, out var notPackable) is { } error)
            return Codec.Fail(error);

        if (type.SpecialType == SpecialType.System_String)
            return new Codec("{0}.WriteString({1});", "reader.ReadString()" + bang, null, null);

        if (type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } named)
        {
            var definition = named.OriginalDefinition.ToDisplayString();
            var element = named.TypeArguments[0];
            var elementName = element.ToDisplayString(CodeFormat);
            switch (definition)
            {
                case "System.ReadOnlySpan<T>" when element.IsUnmanagedType:
                    return new Codec("{0}.WriteSpan({1});", $"reader.ReadArray<{elementName}>()", null, notPackable,
                        $"{Rpc}.RpcPayload.UnmanagedView<{elementName}>(ref reader)");
                case "System.Span<T>" when element.IsUnmanagedType:
                    return new Codec("{0}.WriteSpan({1});", $"reader.ReadArray<{elementName}>()", null, notPackable,
                        $"{Rpc}.RpcPayload.UnmanagedWritableView<{elementName}>(ref reader)");
                case "System.Span<T>":
                case "System.ReadOnlySpan<T>":
                    return new Codec(element.IsUnmanagedType ? "{0}.WriteSpan({1});" : "{0}.WriteArray({1}.ToArray());",
                        $"reader.ReadArray<{elementName}>()", null, notPackable);
                case "System.Memory<T>":
                case "System.ReadOnlyMemory<T>":
                    return new Codec(element.IsUnmanagedType ? "{0}.WriteSpan({1}.Span);" : "{0}.WriteArray({1}.ToArray());",
                        $"reader.ReadArray<{elementName}>()", null, notPackable);
            }
        }

        if (type is IArrayTypeSymbol array)
        {
            var read = $"reader.ReadArray<{array.ElementType.ToDisplayString(CodeFormat)}>(){bang}";
            // ReadArray<T> returns T?[]; the cast drops the element annotation for non-nullable reference elements (CS8620).
            if (array.ElementType.IsReferenceType && array.ElementType.NullableAnnotation != NullableAnnotation.Annotated)
                read = $"({typeName}{(annotatedNullable ? "?" : "")}){read}";
            return new Codec("{0}.WriteArray({1});", read, null, notPackable);
        }

        if (type.TypeKind == TypeKind.Enum || type.IsUnmanagedType)
            return new Codec("{0}.WriteUnmanaged({1});", $"reader.ReadUnmanaged<{typeName}>()", null, null);

        return new Codec("{0}.WriteValue({1});", $"reader.ReadValue<{typeName}>(){bang}", null, notPackable);
    }

    /// <summary>
    /// Returns an error message when <paramref name="type"/> can never be serialized. Sets
    /// <paramref name="notPackable"/> to a type name when it might work but has no visible MemoryPack support.
    /// </summary>
    private static string? ValidateSerializable(ITypeSymbol type, out string? notPackable)
    {
        notPackable = null;

        switch (type.TypeKind)
        {
            case TypeKind.TypeParameter:
                return "type parameters are not supported";
            case TypeKind.Pointer:
            case TypeKind.FunctionPointer:
                return "pointers cannot be sent over the network";
            case TypeKind.Delegate:
                return "delegates cannot be sent over the network";
            case TypeKind.Dynamic:
                return "dynamic cannot be serialized";
            case TypeKind.Error:
                return null; // the compiler already reports this
        }

        if (type.SpecialType == SpecialType.System_Object)
            return "object cannot be serialized; use a concrete [MemoryPackable] type";

        if (type.ToDisplayString() == IRpcContextName)
            return "IRpcContext can't be sent; the caller is not part of the contract";

        if (type.SpecialType == SpecialType.System_String || type.TypeKind == TypeKind.Enum)
            return null;

        if (IsNullableValueType(type, out var underlying))
            return ValidateSerializable(underlying!, out notPackable);

        if (type is IArrayTypeSymbol array)
        {
            if (array.Rank != 1) return "multi-dimensional arrays are not supported";
            return ValidateSerializable(array.ElementType, out notPackable);
        }

        if (type.IsUnmanagedType)
            return null;

        var ns = type.ContainingNamespace?.ToDisplayString() ?? "";
        var fromSystem = ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal);

        if (type is INamedTypeSymbol named)
        {
            // Containers: check what is inside them.
            if (fromSystem && named.IsGenericType)
            {
                foreach (var argument in named.TypeArguments)
                {
                    if (ValidateSerializable(argument, out var innerNotPackable) is { } innerError)
                        return innerError;
                    notPackable ??= innerNotPackable;
                }

                return null;
            }

            if (HasAttribute(named, "MemoryPack.MemoryPackUnionAttribute"))
                return null;

            if (named.TypeKind == TypeKind.Interface)
                return fromSystem ? null : "interfaces need [MemoryPackUnion] to be serializable";

            if (named.IsAbstract && named.TypeKind == TypeKind.Class)
                return "abstract classes need [MemoryPackUnion] to be serializable";

            if (fromSystem || HasAttribute(named, "MemoryPack.MemoryPackableAttribute"))
                return null;

            notPackable = named.ToDisplayString();
        }

        return null;
    }

    private static bool HasAttribute(INamedTypeSymbol type, string attributeName)
        => type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == attributeName);

    #endregion

    #region Emit

    private static void ReportDuplicates(SourceProductionContext context, ImmutableArray<RpcSystemModel> models)
    {
        foreach (var group in models.GroupBy(m => m.SystemId).Where(g => g.Select(m => m.Signature).Distinct().Count() > 1))
        {
            var all = group.ToList();
            for (var i = 1; i < all.Count; i++)
            {
                context.ReportDiagnostic(Diagnostic.Create(RpcGeneratorRules.DuplicateSystemIdRule,
                    all[i].Location?.ToLocation(), all[0].InterfaceFullName.Replace("global::", ""),
                    all[i].InterfaceFullName.Replace("global::", ""), group.Key.ToString("x16")));
            }
        }

        foreach (var group in models.GroupBy(m => (m.RpcName, m.Version)).Where(g => g.Count() > 1))
        {
            var all = group.ToList();
            for (var i = 1; i < all.Count; i++)
            {
                context.ReportDiagnostic(Diagnostic.Create(RpcGeneratorRules.DuplicateSystemNameRule,
                    all[i].Location?.ToLocation(), group.Key.RpcName, group.Key.Version.ToString(),
                    all[0].InterfaceFullName.Replace("global::", ""), all[i].InterfaceFullName.Replace("global::", "")));
            }
        }
    }

    private static void Emit(SourceProductionContext context, RpcSystemModel model)
    {
        foreach (var diagnostic in model.Diagnostics)
            context.ReportDiagnostic(diagnostic.ToDiagnostic());

        // Generating code for a broken interface only buries the real error under follow-up errors.
        if (model.HasErrors)
            return;

        var sb = new IndentedStringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591, CS0618, CA2255, EPC12");
        sb.AppendLine();
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine();
        if (model.Namespace is not null)
        {
            sb.AppendLine($"namespace {model.Namespace};");
            sb.AppendLine();
        }

        EmitDescriptor(sb, model);
        sb.AppendLine();
        EmitRegistration(sb, model);
        sb.AppendLine();
        EmitExtensions(sb, model);
        sb.AppendLine();
        EmitProxy(sb, model);

        context.AddSource(model.HintName, SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static string DescriptorName(RpcSystemModel m) => m.BaseName + "RpcDescriptor";
    private static string ProxyName(RpcSystemModel m) => m.BaseName + "RpcProxy";

    private static string MaskType(int count) => count switch
    {
        <= 8 => "byte",
        <= 16 => "ushort",
        <= 32 => "uint",
        _ => "ulong"
    };

    private static void EmitDescriptor(IndentedStringBuilder sb, RpcSystemModel m)
    {
        sb.AppendLine(CompilerGenerated);
        sb.AppendLine($"file sealed class {DescriptorName(m)} : {Rpc}.IRpcSystemDescriptor");
        sb.EnterScope();
        sb.AppendLine($"public static readonly {DescriptorName(m)} Instance = new();");
        sb.AppendLine();
        sb.AppendLine($"public const string Signature = \"{m.Signature}\";");
        sb.AppendLine();
        sb.AppendLine("public string SystemSignature => Signature;");
        sb.AppendLine($"public {Rpc}.RpcSystemId SystemId => new(0x{m.SystemId:X16}UL);");
        sb.AppendLine($"public string Name => {SymbolDisplay.FormatLiteral(m.RpcName, quote: true)};");
        var methodNames = string.Join(", ",
            m.Methods.Select(method => SymbolDisplay.FormatLiteral(method.Name.TrimStart('@'), quote: true)));
        sb.AppendLine($"public global::System.Collections.Generic.IReadOnlyList<string> MethodNames {{ get; }} = [{methodNames}];");
        sb.AppendLine($"public global::System.Type SystemType => typeof({m.InterfaceFullName});");
        sb.AppendLine(m.MaxPayloadBytes == 0
            ? $"public int MaxPayloadBytes => {Rpc}.RpcLimits.DefaultMaxPayloadBytes;"
            : $"public int MaxPayloadBytes => {m.MaxPayloadBytes};");
        sb.AppendLine($"public long SendBufferBytes => {m.SendBufferBytes}L;");
        sb.AppendLine($"public {Rpc}.RpcDispatch DispatchMode => ({Rpc}.RpcDispatch){m.Dispatch};");
        sb.AppendLine();
        sb.AppendLine($"public {Rpc}.IRpcSystem CreateProxy({Rpc}.IRpcContext context) => new {ProxyName(m)}(context);");
        sb.AppendLine();

        // MethodIdToString
        sb.AppendLine("public string MethodIdToString(ushort methodId) => methodId switch");
        sb.EnterScope();
        foreach (var method in m.Methods)
            sb.AppendLine($"{method.Id} => \"{method.DebugSignature}\",");
        sb.AppendLine("_ => $\"Unknown(methodId={methodId})\"");
        sb.ExitScope(addSemicolon: true);
        sb.AppendLine();

        // DispatchDebug
        sb.AppendLine("public string DispatchDebug(ushort methodId, global::System.ReadOnlySpan<byte> payload)");
        sb.EnterScope();
        sb.AppendLine($"using var __rpc_state = {MemoryPack}.MemoryPackReaderOptionalStatePool.Rent({MemoryPack}.MemoryPackSerializerOptions.Default);");
        sb.AppendLine($"var reader = new {MemoryPack}.MemoryPackReader(payload, __rpc_state);");
        sb.AppendLine("try");
        sb.EnterScope();
        sb.AppendLine("switch (methodId)");
        sb.EnterScope();
        foreach (var method in m.Methods)
        {
            sb.AppendLine($"case {method.Id}:");
            sb.EnterScope();
            var wire = EmitReadArguments(sb, method);
            var parts = wire.Select(p => $"\"{p.Name.TrimStart('@')}=\" + {Rpc}.RpcDebug.Format({p.Local})");
            sb.AppendLine(wire.Count == 0
                ? $"return \"{method.Name.TrimStart('@')}()\";"
                : $"return \"{method.Name.TrimStart('@')}(\" + string.Join(\", \", new string[] {{ {string.Join(", ", parts)} }}) + \")\";");
            sb.ExitScope();
        }

        sb.AppendLine("default:");
        sb.Indent();
        sb.AppendLine("return $\"Unknown(methodId={methodId})\";");
        sb.Unindent();
        sb.ExitScope();
        sb.ExitScope();
        sb.AppendLine("catch (global::System.Exception e)");
        sb.EnterScope();
        sb.AppendLine("return $\"{MethodIdToString(methodId)} <undecodable payload: {e.Message}>\";");
        sb.ExitScope();
        sb.AppendLine("finally");
        sb.EnterScope();
        sb.AppendLine("reader.Dispose();");
        sb.ExitScope();
        sb.ExitScope();
        sb.AppendLine();

        // Dispatch
        sb.AppendLine($"public void Dispatch({Rpc}.IRpcSystem implementation, {Rpc}.IRpcContext context, ushort methodId, global::System.ReadOnlySpan<byte> payload)");
        sb.EnterScope();
        sb.AppendLine($"var __rpc_impl = ({m.InterfaceFullName})implementation;");
        sb.AppendLine($"var __rpc_previous = {Rpc}.RpcContext.CurrentInternal;");
        sb.AppendLine($"{Rpc}.RpcContext.CurrentInternal = context;");
        sb.AppendLine($"using var __rpc_state = {MemoryPack}.MemoryPackReaderOptionalStatePool.Rent({MemoryPack}.MemoryPackSerializerOptions.Default);");
        sb.AppendLine($"var reader = new {MemoryPack}.MemoryPackReader(payload, __rpc_state);");
        sb.AppendLine("try");
        sb.EnterScope();
        sb.AppendLine("switch (methodId)");
        sb.EnterScope();
        foreach (var method in m.Methods)
        {
            sb.AppendLine($"case {method.Id}:");
            sb.EnterScope();
            var wire = EmitReadArguments(sb, method, views: true);
            var args = wire.Select(w => w.Local);
            sb.AppendLine($"__rpc_impl.{method.Name}({string.Join(", ", args)});");
            sb.AppendLine("return;");
            sb.ExitScope();
        }

        sb.AppendLine("default:");
        sb.Indent();
        sb.AppendLine($"throw new {Rpc}.RpcProtocolException($\"Unknown method id {{methodId}} for RPC system '{{Signature}}'\");");
        sb.Unindent();
        sb.ExitScope();
        sb.ExitScope();
        sb.AppendLine("finally");
        sb.EnterScope();
        sb.AppendLine("reader.Dispose();");
        sb.AppendLine($"{Rpc}.RpcContext.CurrentInternal = __rpc_previous;");
        sb.ExitScope();
        sb.ExitScope();

        sb.ExitScope();
    }

    /// <summary>
    /// Emits locals that decode every wire parameter of <paramref name="method"/> from <c>reader</c>. With
    /// <paramref name="views"/>, parameters that support it are read as views into the payload.
    /// </summary>
    private static List<(string Name, string Local)> EmitReadArguments(IndentedStringBuilder sb, RpcMethodModel method,
        bool views = false)
    {
        var wire = method.Parameters.ToList();
        var nullableCount = wire.Count(p => p.IsNullableValueType);
        var maskType = MaskType(nullableCount);
        if (nullableCount > 0)
            sb.AppendLine($"var __rpc_nullMask = reader.ReadUnmanaged<{maskType}>();");

        var result = new List<(string, string)>();
        var nullableIndex = 0;
        for (var i = 0; i < wire.Count; i++)
        {
            var p = wire[i];
            var local = $"__rpc_arg{i}";
            if (p.IsNullableValueType)
            {
                sb.AppendLine($"var {local} = (__rpc_nullMask & ({maskType})(1UL << {nullableIndex})) != 0 ? ({p.DeclaredType})({p.ReadExpression}) : null;");
                nullableIndex++;
            }
            else
            {
                sb.AppendLine($"var {local} = {(views ? p.ViewReadExpression ?? p.ReadExpression : p.ReadExpression)};");
            }

            result.Add((p.Name, local));
        }

        return result;
    }

    private static void EmitRegistration(IndentedStringBuilder sb, RpcSystemModel m)
    {
        var className = "__AjivaRpcRegistration_" + new string(m.InterfaceFullName.Replace("global::", "")
            .Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
        sb.AppendLine(CompilerGenerated);
        sb.AppendLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
        sb.AppendLine($"internal static class {className}");
        sb.EnterScope();
        sb.AppendLine("[global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine("internal static void Register()");
        sb.EnterScope();
        sb.AppendLine($"{Rpc}.RpcSystemDescriptors.Register({DescriptorName(m)}.Instance);");
        foreach (var type in m.MemoryPackTypes)
            sb.AppendLine($"{Rpc}.RpcMemoryPackWarmup.Register<{type}>();");
        sb.ExitScope();
        sb.ExitScope();
    }

    private static void EmitExtensions(IndentedStringBuilder sb, RpcSystemModel m)
    {
        const string services = "global::Microsoft.Extensions.DependencyInjection.IServiceCollection";
        sb.AppendLine(CompilerGenerated);
        sb.AppendLine($"{(m.IsPublic ? "public" : "internal")} static class {m.BaseName}RpcExtensions");
        sb.EnterScope();
        sb.AppendLine("/// <summary>");
        sb.AppendLine($"/// Registers <see cref=\"{m.InterfaceFullName.Replace("global::", "")}\"/> as callable from this side: proxies obtained via");
        sb.AppendLine("/// <c>GetProxy</c> send calls to the remote implementation.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine($"public static {services} Add{m.BaseName}Proxy(this {services} services)");
        sb.Indent();
        sb.AppendLine($"=> {Rpc}.RpcServiceCollectionExtensions.AddRpcProxy(services, {DescriptorName(m)}.Instance);");
        sb.Unindent();
        sb.ExitScope();
    }

    private static void EmitProxy(IndentedStringBuilder sb, RpcSystemModel m)
    {
        sb.AppendLine(CompilerGenerated);
        sb.AppendLine($"file sealed class {ProxyName(m)} : {m.InterfaceFullName}");
        sb.EnterScope();
        sb.AppendLine($"private readonly {Rpc}.IRpcContext __rpcContext;");
        sb.AppendLine();
        sb.AppendLine($"public {ProxyName(m)}({Rpc}.IRpcContext context) => __rpcContext = context;");

        foreach (var method in m.Methods)
        {
            sb.AppendLine();
            var signature = string.Join(", ", method.Parameters.Select(p => $"{p.DeclaredType} {p.Name}"));
            sb.AppendLine($"void {m.InterfaceFullName}.{method.Name}({signature})");
            sb.EnterScope();
            sb.AppendLine("var __rpc_message = new global::Engine.Common.Core.Networking.Rpc.SerializedMessage();");
            sb.AppendLine("try");
            sb.EnterScope();
            sb.AppendLine($"var __rpc_writer = new {MemoryPack}.MemoryPackWriter<{MemoryPack}.Internal.ReusableLinkedArrayBufferWriter>(ref __rpc_message.Writer, __rpc_message.State);");

            var wire = method.Parameters.ToList();
            var nullable = wire.Where(p => p.IsNullableValueType).ToList();
            if (nullable.Count > 0)
            {
                var maskType = MaskType(nullable.Count);
                sb.AppendLine($"{maskType} __rpc_nullMask = 0;");
                for (var i = 0; i < nullable.Count; i++)
                    sb.AppendLine($"if ({nullable[i].Name}.HasValue) __rpc_nullMask |= ({maskType})(1UL << {i});");
                sb.AppendLine("__rpc_writer.WriteUnmanaged(__rpc_nullMask);");
            }

            foreach (var p in wire)
            {
                if (p.IsNullableValueType)
                {
                    sb.AppendLine($"if ({p.Name}.HasValue)");
                    sb.Indent();
                    sb.AppendLine(string.Format(p.WriteFormat, "__rpc_writer", p.Name + ".Value"));
                    sb.Unindent();
                }
                else
                {
                    sb.AppendLine(string.Format(p.WriteFormat, "__rpc_writer", p.Name));
                }
            }

            sb.AppendLine("__rpc_writer.Flush();");
            sb.AppendLine($"{Rpc}.RpcSender.Send<{m.InterfaceFullName}>(__rpcContext, {method.Id}, ref __rpc_message);");
            sb.ExitScope();
            sb.AppendLine("finally");
            sb.EnterScope();
            sb.AppendLine("__rpc_message.Dispose();");
            sb.ExitScope();
            sb.ExitScope();
        }

        sb.ExitScope();
    }

    #endregion
}
