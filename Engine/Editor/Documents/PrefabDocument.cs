using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Engine.Common.Core.Assets;
using Engine.Server.Core.Assets.Cooking;

namespace Engine.Editor.Documents;

/// <summary>One entity inside an editable <see cref="PrefabDocument"/>.</summary>
public sealed class PrefabNode
{
    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Entity";
    public i32 Parent { get; set; } = -1;

    /// <summary>
    /// The prefab the entity stands for: a file relative to this one's, or one of the catalog. The entity's place is
    /// that of the whole prefab then, and its other components replace those of the prefab's first entity.
    /// </summary>
    public string? Prefab { get; set; }

    /// <summary>Component name -> JSON object preserving raw asset ref strings (e.g. <c>cube.obj#mesh/Cube</c>).</summary>
    public Dictionary<string, JsonObject> Components { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Editable in-memory document for <c>*.prefab.json</c> files. Round-trips cleanly to the exact JSON schema
/// <c>PrefabCooker</c> expects (with <c>UnmappedMemberHandling.Disallow</c>), and keeps the file's comments and layout
/// (<see cref="SourceJson"/>).
/// </summary>
public sealed class PrefabDocument
{
    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>The file as last read or written.</summary>
    private string? _source;

    public string? FilePath { get; set; }
    public string DisplayName => FilePath is not null ? Path.GetFileName(FilePath) : "Untitled.prefab.json";
    public bool Dirty { get; set; }
    public List<PrefabNode> Nodes { get; } = [];

    public static PrefabDocument CreateEmpty(string? filePath = null)
    {
        var doc = new PrefabDocument { FilePath = filePath };
        var root = new PrefabNode { Name = "Root", Parent = -1 };
        root.Components["Renderable"] = new JsonObject
        {
            ["Mesh"] = "",
            ["Material"] = "",
        };
        doc.Nodes.Add(root);
        return doc;
    }

    public static PrefabDocument Load(string filePath)
    {
        var full = Path.GetFullPath(filePath);
        return Parse(File.ReadAllText(full), full);
    }

    public static PrefabDocument Parse(string json, string? filePath = null)
    {
        var doc = new PrefabDocument { FilePath = filePath, _source = json };
        var root = JsonNode.Parse(json, documentOptions: ParseOptions)?.AsObject()
                   ?? throw new InvalidDataException("Prefab JSON must be an object.");

        if (root["entities"] is JsonArray entities)
        {
            for (var i = 0; i < entities.Count; i++)
            {
                if (entities[i] is not JsonObject obj) continue;
                var node = new PrefabNode
                {
                    Name = i == 0 ? "Root" : $"Entity {i}",
                    Parent = obj["parent"]?.GetValue<i32>() ?? -1,
                    Prefab = obj["prefab"]?.GetValue<string>(),
                };

                if (obj["components"] is JsonObject comps)
                {
                    foreach (var (compName, compVal) in comps)
                    {
                        if (compVal is JsonObject compObj)
                            node.Components[compName] = compObj.DeepClone().AsObject();
                    }
                }

                doc.Nodes.Add(node);
            }
        }

        doc.Dirty = false;
        return doc;
    }

    public string ToJson()
    {
        var entities = new JsonArray();
        foreach (var node in Nodes)
        {
            var obj = new JsonObject();
            if (node.Parent >= 0)
                obj["parent"] = node.Parent;
            if (!string.IsNullOrEmpty(node.Prefab))
                obj["prefab"] = node.Prefab;

            var comps = new JsonObject();
            foreach (var (name, data) in node.Components)
                comps[name] = data.DeepClone();
            if (comps.Count > 0 || string.IsNullOrEmpty(node.Prefab)) obj["components"] = comps;
            entities.Add(obj);
        }

        var root = new JsonObject { ["entities"] = entities };
        return SourceJson.Write(root, _source);
    }

    public void Save(string? path = null)
    {
        var target = path ?? FilePath ?? throw new InvalidOperationException("No file path set for prefab save.");
        FilePath = Path.GetFullPath(target);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        _source = ToJson();
        File.WriteAllText(FilePath, _source);
        Dirty = false;
    }

    /// <summary>What a cook makes of the document as it is now.</summary>
    /// <param name="nested">What is in a prefab that this one contains; null leaves it out.</param>
    /// <exception cref="InvalidDataException">It wouldn't cook.</exception>
    [RequiresUnreferencedCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
    [RequiresDynamicCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
    public PrefabData ToData(ComponentReader components, Func<string, PrefabData?> nested)
    {
        var data = PrefabNesting.Flatten([.. Nodes.Select(node => new PrefabPart(node.Parent,
            components.Read(node.Components.Select(component => KeyValuePair.Create(component.Key, (JsonNode?)component.Value)), node.Name),
            string.IsNullOrEmpty(node.Prefab) ? null : nested(node.Prefab)))]);
        PrefabSpawner.Validate(data);
        return data;
    }

    /// <summary>The ids of the nodes from the outermost to this one. Empty if there is no such node.</summary>
    public IReadOnlyList<string> PathTo(string nodeId)
    {
        List<string> path = [];
        for (var i = IndexOf(nodeId); i >= 0; i = Nodes[i].Parent) path.Insert(0, Nodes[i].Id);
        return path;
    }

    public i32 IndexOf(string nodeId)
    {
        for (var i = 0; i < Nodes.Count; i++)
            if (Nodes[i].Id == nodeId) return i;
        return -1;
    }

    public PrefabNode AddNode(i32 parentIndex = -1, string? name = null)
    {
        var node = new PrefabNode
        {
            Name = name ?? $"Entity {Nodes.Count}",
            Parent = parentIndex >= 0 && parentIndex < Nodes.Count ? parentIndex : -1,
        };
        Nodes.Add(node);
        Dirty = true;
        return node;
    }

    public PrefabNode? DuplicateNode(i32 index)
    {
        if ((u32)index >= (u32)Nodes.Count) return null;
        var src = Nodes[index];
        var copy = new PrefabNode
        {
            Name = src.Name + " Copy",
            Parent = src.Parent,
            Prefab = src.Prefab,
        };
        foreach (var (k, v) in src.Components)
            copy.Components[k] = v.DeepClone().AsObject();
        Nodes.Add(copy);
        Dirty = true;
        return copy;
    }

    public bool DeleteNode(i32 index)
    {
        if ((u32)index >= (u32)Nodes.Count) return false;
        var removedParent = Nodes[index].Parent;
        Nodes.RemoveAt(index);

        for (var i = 0; i < Nodes.Count; i++)
        {
            if (Nodes[i].Parent == index) Nodes[i].Parent = removedParent;
            else if (Nodes[i].Parent > index) Nodes[i].Parent--;
        }

        Dirty = true;
        return true;
    }

    public bool ReparentNode(i32 index, i32 newParent)
    {
        if ((u32)index >= (u32)Nodes.Count) return false;
        if (newParent == index || newParent < -1 || newParent >= Nodes.Count) return false;

        // Prevent cycles.
        var cur = newParent;
        var guard = 0;
        while (cur >= 0 && guard++ < Nodes.Count)
        {
            if (cur == index) return false;
            cur = Nodes[cur].Parent;
        }

        Nodes[index].Parent = newParent;
        Dirty = true;
        return true;
    }

    public static (Vector3 Position, Quaternion Rotation, Vector3 Scale) GetLocalTransform(PrefabNode node)
    {
        var pos = ReadVec3(node.Components.GetValueOrDefault("Position")?["Value"], Vector3.Zero);
        var rot = ReadQuat(node.Components.GetValueOrDefault("Rotation")?["Value"], Quaternion.Identity);
        var scale = ReadVec3(node.Components.GetValueOrDefault("Scale")?["Value"], Vector3.One);
        return (pos, rot, scale);
    }

    public void SetLocalTransform(PrefabNode node, Vector3 position, Quaternion rotation, Vector3 scale)
    {
        if (position != Vector3.Zero || node.Components.ContainsKey("Position"))
            node.Components["Position"] = new JsonObject { ["Value"] = WriteVec3(position) };
        if (rotation != Quaternion.Identity || node.Components.ContainsKey("Rotation"))
            node.Components["Rotation"] = new JsonObject { ["Value"] = WriteQuat(Quaternion.Normalize(rotation)) };
        if (scale != Vector3.One || node.Components.ContainsKey("Scale"))
            node.Components["Scale"] = new JsonObject { ["Value"] = WriteVec3(scale) };
        Dirty = true;
    }

    /// <summary>Where <see cref="PrefabSpawner"/> puts the entity: scale isn't inherited.</summary>
    public (Vector3 Position, Quaternion Rotation, Vector3 Scale) ComputeWorldTransform(i32 index)
    {
        var (pos, rot, scale) = GetLocalTransform(Nodes[index]);
        var parent = Nodes[index].Parent;
        var guard = 0;
        while (parent >= 0 && parent < Nodes.Count && guard++ < Nodes.Count)
        {
            var (pp, pr, _) = GetLocalTransform(Nodes[parent]);
            pos = pp + Vector3.Transform(pos, pr);
            rot = Quaternion.Normalize(pr * rot);
            parent = Nodes[parent].Parent;
        }

        return (pos, rot, scale);
    }

    public static Vector3 ReadVec3(JsonNode? node, Vector3 fallback)
    {
        if (node is not JsonArray arr || arr.Count < 3) return fallback;
        return new Vector3(
            arr[0]?.GetValue<f32>() ?? fallback.X,
            arr[1]?.GetValue<f32>() ?? fallback.Y,
            arr[2]?.GetValue<f32>() ?? fallback.Z);
    }

    public static Quaternion ReadQuat(JsonNode? node, Quaternion fallback)
    {
        if (node is not JsonArray arr || arr.Count < 4) return fallback;
        var q = new Quaternion(
            arr[0]?.GetValue<f32>() ?? fallback.X,
            arr[1]?.GetValue<f32>() ?? fallback.Y,
            arr[2]?.GetValue<f32>() ?? fallback.Z,
            arr[3]?.GetValue<f32>() ?? fallback.W);
        return q.LengthSquared() > 1e-6f ? Quaternion.Normalize(q) : fallback;
    }

    public static JsonArray WriteVec3(Vector3 v) =>
        new(Round(v.X), Round(v.Y), Round(v.Z));

    public static JsonArray WriteQuat(Quaternion q) =>
        new(Round(q.X), Round(q.Y), Round(q.Z), Round(q.W));

    private static f32 Round(f32 v) => MathF.Abs(v) < 1e-5f ? 0f : MathF.Round(v, 5);
}
