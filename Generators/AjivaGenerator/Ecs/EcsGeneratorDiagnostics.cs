using Microsoft.CodeAnalysis;

namespace AjivaGenerator.Ecs;

public static class EcsGeneratorRules
{
    private const string Category = "EcsGenerator";

    public static readonly DiagnosticDescriptor ConflictingFlagsRule = new(
        id: "ECS001",
        title: "Conflicting component flags",
        messageFormat: "Component '{0}' has conflicting flags: Dense and Sparse cannot be used together",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor MustBeStructRule = new(
        id: "ECS002", 
        title: "Must be a struct",
        messageFormat: "ECS component '{0}' must be a struct",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor MustImplementIComponentRule = new(
        id: "ECS003",
        title: "Must implement IComponent",
        messageFormat: "ECS component '{0}' must implement IComponent interface",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidFlagCombinationRule = new(
        id: "ECS004",
        title: "Invalid flag combination",
        messageFormat: "Component '{0}' has invalid flag combination: {1}",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NoStorageFlagsRule = new(
        id: "ECS005",
        title: "No storage flags specified",
        messageFormat: "Component '{0}' must specify either Dense or Sparse storage flag",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ConflictingSyncFlagsRule = new(
        id: "ECS006",
        title: "Conflicting sync flags",
        messageFormat: "Component '{0}' has conflicting sync flags: {1}",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor MustBePartialRule = new(
        id: "ECS007",
        title: "Must be partial",
        messageFormat: "ECS component '{0}' must be declared as partial",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor MustUsePrimaryConstructorRule = new(
        id: "ECS008",
        title: "Must use primary constructor",
        messageFormat: "ECS component '{0}' must use a primary constructor with parameters",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateTypeIdRule = new(
        id: "ECS009",
        title: "Duplicate component type id",
        messageFormat: "Components '{0}' and '{1}' have the same type id {2}; rename one of them",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor MustBeTopLevelRule = new(
        id: "ECS010",
        title: "Must be a top-level type",
        messageFormat: "ECS component '{0}' must not be nested in another type",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);
}
