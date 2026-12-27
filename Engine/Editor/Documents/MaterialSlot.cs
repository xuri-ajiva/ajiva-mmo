using System.Text.Json.Nodes;
using Engine.Editor.Assets;
using Engine.Editor.Workspace;
using Engine.Common.Core.Assets;

namespace Engine.Editor.Documents;

/// <summary>A place in a document, or on a live entity, that names a material.</summary>
/// <param name="Name">What the material is called in the document, such as the model's name for it.</param>
/// <param name="Reference">The material as the document names it.</param>
/// <param name="DocumentPath">What <paramref name="Reference"/> is relative to.</param>
/// <param name="Assign">Puts another material there, as the document would name it.</param>
public sealed record MaterialSlot(string Name, string Reference, string DocumentPath, IReadOnlyDictionary<string, string>? Aliases,
    Action<string> Assign)
{
    /// <summary>Whether it is on a server, where only what is in the catalog can be used.</summary>
    public bool IsLive { get; init; }

    /// <summary>The material file it uses, or null for a material of a model or of the catalog.</summary>
    public string? File => AssetPreviewResolver.MaterialFile(Reference, DocumentPath, Aliases);

    /// <summary>
    /// <see cref="Reference"/> for a file in another folder, or null for a catalog key, which files can't start from.
    /// </summary>
    public string? ReferenceFrom(string folder)
    {
        var hash = Reference.IndexOf('#');
        var part = hash < 0 ? "" : Reference[hash..];
        if (part.Length == 0 && File is null) return null;
        var file = File ?? AssetPreviewResolver.SourceFile(Reference, DocumentPath, Aliases);
        return System.IO.File.Exists(file) ? RelativePath(folder, file) + part : null;
    }

    public void AssignFile(string file) => Assign(RelativePath(Path.GetDirectoryName(DocumentPath)!, file));

    private static string RelativePath(string folder, string file) => Path.GetRelativePath(folder, file).Replace('\\', '/');

    /// <summary>The material of a prefab node's mesh.</summary>
    public static IReadOnlyList<MaterialSlot> Of(PrefabDocument document, PrefabNode node, Action changed)
    {
        var key = node.Components.Keys.FirstOrDefault(name => name.Equals("Renderable", StringComparison.OrdinalIgnoreCase));
        if (key is null) return [];
        var renderable = node.Components[key];
        return [new MaterialSlot(node.Name, Text(renderable["Material"]), PathOf(document.FilePath, "Props"), null, reference =>
        {
            renderable["Material"] = reference;
            changed();
        })];
    }

    /// <summary>The material of a level node's mesh, or those of its model, which the node can replace.</summary>
    public static IReadOnlyList<MaterialSlot> Of(LevelDocument document, LevelNode node, PreviewAssets assets,
        Func<AssetId, bool> catalogContains, Action changed)
    {
        var path = PathOf(document.FilePath, "Levels");
        List<MaterialSlot> slots = [];
        if (!string.IsNullOrEmpty(node.Mesh))
            slots.Add(new MaterialSlot(node.Name, node.Material ?? "", path, document.Assets, reference =>
            {
                node.Material = reference;
                changed();
            }));

        if (string.IsNullOrEmpty(node.Model) ||
            AssetPreviewResolver.ResolveModelKeyPrefix(node.Model, path, document.Assets, catalogContains) is not { } key ||
            assets.Model(AssetId.FromKey($"{key}/level"), out _) is not { } model) return slots;

        var replaced = node.Extras.GetValueOrDefault("materials") as JsonObject;
        foreach (var id in model.Instances.Select(part => part.Material).Distinct())
        {
            if (assets.Material(id, out _)?.Name is not { } name) continue;
            slots.Add(new MaterialSlot(name, Text(replaced?[name]) is { Length: > 0 } other ? other : $"{node.Model}#material/{name}",
                path, document.Assets, reference =>
                {
                    if (node.Extras.GetValueOrDefault("materials") is not JsonObject materials)
                        node.Extras["materials"] = materials = [];
                    materials[name] = reference;
                    changed();
                }));
        }

        return slots;
    }

    private static string PathOf(string? file, string folder) => file ?? Path.Combine(EditorPaths.FindContentRoot(), folder, "unsaved.json");

    private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
}
