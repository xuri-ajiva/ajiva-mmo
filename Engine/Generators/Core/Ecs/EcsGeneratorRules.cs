using Microsoft.CodeAnalysis;

namespace Engine.Generators.Core.Ecs;

public static class EcsGeneratorRules
{
    private const string Category = "EcsGenerator";

    public static readonly DiagnosticDescriptor MustBePartialRule = Error("ECS007", "Must be partial",
        "ECS component '{0}' must be declared as partial");

    public static readonly DiagnosticDescriptor DuplicateTypeIdRule = Error("ECS009", "Duplicate component type id",
        "Components '{0}' and '{1}' have the same type id {2}; rename one of them");

    public static readonly DiagnosticDescriptor MustBeTopLevelRule = Error("ECS010", "Must be a top-level type",
        "ECS component '{0}' must not be nested in another type or be generic");

    public static readonly DiagnosticDescriptor NotSerializableRule = Error("ECS011", "Synced component can't be sent",
        "ECS component '{0}' is synced but holds references; make it [MemoryPackable] or set Sync to None");

    private static DiagnosticDescriptor Error(string id, string title, string message) =>
        new(id, title, message, Category, DiagnosticSeverity.Error, isEnabledByDefault: true);
}
