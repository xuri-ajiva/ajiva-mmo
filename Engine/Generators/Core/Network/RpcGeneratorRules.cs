using Microsoft.CodeAnalysis;

namespace Engine.Generators.Core.Network;

/// <summary>
/// Diagnostic rules for the RPC source generator
/// </summary>
public static class RpcGeneratorRules
{
    private const string Category = "RpcSystem";

    public static readonly DiagnosticDescriptor MustImplementIRpcSystemRule = new(
        "RPC001",
        "Interface must implement IRpcSystem",
        "Type '{0}' marked with [RpcSystem] must implement IRpcSystem interface",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedParameterTypeRule = new(
        "RPC002",
        "Unsupported parameter type for RPC method",
        "Method '{0}' has parameter '{1}' with unsupported type '{2}': {3}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidReturnTypeRule = new(
        "RPC003",
        "Invalid return type for RPC method",
        "Method '{0}' has invalid return type '{1}'; RPC methods are fire-and-forget and must return void",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NoMethodsWarning = new(
        "RPC005",
        "RPC system has no methods",
        "RPC system '{0}' has no methods defined",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnexpectedAttributeError = new(
        "RPC006",
        "Unexpected attribute format",
        "The [RpcSystem] attribute on type '{0}' is invalid: {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedParameterModifierRule = new(
        "RPC007",
        "Unsupported parameter modifier",
        "Method '{0}' parameter '{1}' uses '{2}'; RPC parameters must be passed by value",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor GenericMethodRule = new(
        "RPC008",
        "Generic RPC methods are not supported",
        "Method '{0}' is generic; RPC methods cannot have type parameters",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedMemberRule = new(
        "RPC009",
        "Unsupported member in RPC system",
        "RPC system '{0}' declares {1} '{2}'; only abstract void methods are allowed",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedInterfaceShapeRule = new(
        "RPC010",
        "Unsupported RPC system interface",
        "RPC system '{0}' is not supported: {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateSystemNameRule = new(
        "RPC011",
        "Duplicate RPC system name",
        "RPC system name '{0}' version {1} is used by both '{2}' and '{3}'",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor TooManyNullableParametersRule = new(
        "RPC012",
        "Too many nullable parameters",
        "Method '{0}' has {1} nullable value type parameters; at most 64 are supported",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NotMemoryPackableWarning = new(
        "RPC013",
        "Parameter type may not be serializable",
        "Method '{0}' parameter '{1}' has type '{2}' which is not [MemoryPackable]; make sure a MemoryPack formatter is registered for it",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor TooManyMethodsRule = new(
        "RPC014",
        "Too many RPC methods",
        "RPC system '{0}' has {1} methods; at most 255 are supported, because a method id is one byte on the wire; split the system",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ContextParameterRule = new(
        "RPC015",
        "The caller is not a parameter",
        "Method '{0}' parameter '{1}' is an IRpcContext; the caller is not part of the contract. Serve the system per connection (QServer.Serve with a factory) or read RpcContext.CurrentAs<T>() in the handler.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateSystemIdRule = new(
        "RPC017",
        "Two RPC systems have the same id",
        "RPC systems '{0}' and '{1}' have the same system id {2}; bump the version of one of them or change one of its methods",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor MutableSpanWarning = new(
        "RPC016",
        "Span parameter is a view into the received message",
        "Method '{0}' parameter '{1}' is a Span<T>; the receiver gets a view into the received message, which is discarded after the call, so writing to it has no effect. Use ReadOnlySpan<T>, or Memory<T> for a copy the handler owns.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);
}
