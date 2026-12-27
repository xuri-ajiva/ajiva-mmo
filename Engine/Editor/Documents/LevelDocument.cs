using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Engine.Editor.Documents;

/// <summary>One node inside an editable <see cref="LevelDocument"/>.</summary>
public sealed class LevelNode
{
    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Node";
    public Vector3 Position { get; set; } = Vector3.Zero;
    public Quaternion Rotation { get; set; } = Quaternion.Identity;
    public Vector3 Scale { get; set; } = Vector3.One;
    public string? Channels { get; set; }
    public List<string> Tags { get; } = [];
    public string? Mesh { get; set; }
    public string? Material { get; set; }
    public string? Model { get; set; }
    public string? Prefab { get; set; }

    /// <summary>False turns off the shadows of all that the node's mesh, model or prefab draws.</summary>
    public bool CastShadows { get; set; } = true;

    /// <summary>The key of the level that a node puts into its own, in <see cref="Extras"/>.</summary>
    public const string SubLevelKey = "sublevel";

    /// <summary>Another level that the node puts into this one, or null: which one, and whether it is always there.</summary>
    public JsonObject? SubLevel => Extras.GetValueOrDefault(SubLevelKey) as JsonObject;

    /// <summary>The level that <see cref="SubLevel"/> names, as the document writes it.</summary>
    public string? SubLevelReference => SubLevel?["level"] is JsonValue value && value.TryGetValue<string>(out var level) ? NullIfBlank(level) : null;

    private static string? NullIfBlank(string text) => string.IsNullOrWhiteSpace(text) ? null : text;

    /// <summary>Additional JSON properties preserved verbatim on save (physics, light, probe, zone, trigger, marker, script, sublevel, etc.).</summary>
    public Dictionary<string, JsonNode?> Extras { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<LevelNode> Children { get; } = [];

    /// <summary>What the file spells out, so it stays there even at its default, such as a position of zero.</summary>
    internal HashSet<string> Written { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The rotation in the file and what it was read as: several angles can mean the same rotation.</summary>
    internal (JsonNode Text, Quaternion Value)? WrittenRotation { get; set; }
}

/// <summary>
/// Editable in-memory document for <c>*.level.json</c> files. Round-trips cleanly to the exact JSON schema
/// <c>LevelCooker</c> expects without losing physics materials, environment, lights, probes, zones, triggers, or scripts,
/// and keeps the file's comments and layout (<see cref="SourceJson"/>).
/// </summary>
public sealed class LevelDocument
{
    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly HashSet<string> KnownNodeKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "name", "position", "rotation", "scale", "channels", "tags",
        "mesh", "material", "model", "prefab", "castShadows", "children",
    };

    /// <summary>The file as last read or written.</summary>
    private string? _source;

    public string? FilePath { get; set; }
    public string DisplayName => FilePath is not null ? Path.GetFileName(FilePath) : "Untitled.level.json";
    public bool Dirty { get; set; }

    public Dictionary<string, string> Assets { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Preload { get; } = new(StringComparer.OrdinalIgnoreCase);
    public JsonObject? PhysicsMaterials { get; set; }
    public JsonObject? Environment { get; set; }
    public List<LevelNode> Nodes { get; } = [];

    public static LevelDocument CreateEmpty(string? filePath = null)
    {
        var doc = new LevelDocument
        {
            FilePath = filePath,
            Environment = new JsonObject
            {
                ["sun"] = new JsonObject { ["timeOfDay"] = 10.0f, ["sunriseHeading"] = 40f },
                ["sky"] = new JsonObject { ["enabled"] = true, ["brightness"] = 1.0f },
                ["fog"] = new JsonObject { ["enabled"] = false },
            },
        };
        doc.Assets["cube"] = "../Props/cube.obj";
        doc.Assets["shapes"] = "../Props/shapes.obj";
        doc.Nodes.Add(new LevelNode
        {
            Name = "Ground",
            Position = new Vector3(0, -1, 0),
            Scale = new Vector3(40, 2, 40),
            Mesh = "@cube#mesh/Cube",
            Material = "@shapes#material/Stone",
        });
        return doc;
    }

    public static LevelDocument Load(string filePath)
    {
        var full = Path.GetFullPath(filePath);
        return Parse(File.ReadAllText(full), full);
    }

    public static LevelDocument Parse(string json, string? filePath = null)
    {
        var doc = new LevelDocument { FilePath = filePath, _source = json };
        var root = JsonNode.Parse(json, documentOptions: ParseOptions)?.AsObject()
                   ?? throw new InvalidDataException("Level JSON must be an object.");

        if (root["assets"] is JsonObject assets)
            foreach (var (k, v) in assets)
                if (v is not null) doc.Assets[k] = v.GetValue<string>();

        if (root["preload"] is JsonObject preload)
            foreach (var (k, v) in preload)
                if (v is not null) doc.Preload[k] = v.GetValue<string>();

        if (root["physicsMaterials"] is JsonObject mats)
            doc.PhysicsMaterials = mats.DeepClone().AsObject();

        if (root["environment"] is JsonObject env)
            doc.Environment = env.DeepClone().AsObject();

        if (root["nodes"] is JsonArray nodes)
            foreach (var item in nodes)
                if (item is JsonObject obj) doc.Nodes.Add(ParseNode(obj));

        doc.Dirty = false;
        return doc;
    }

    private static LevelNode ParseNode(JsonObject obj)
    {
        var node = new LevelNode
        {
            Name = obj["name"]?.GetValue<string>() ?? "Node",
            Position = PrefabDocument.ReadVec3(obj["position"], Vector3.Zero),
            Rotation = ParseLevelRotation(obj["rotation"]),
            Scale = PrefabDocument.ReadVec3(obj["scale"], Vector3.One),
            Channels = obj["channels"]?.ToJsonString().Trim('"'),
            Mesh = obj["mesh"]?.GetValue<string>(),
            Material = obj["material"]?.GetValue<string>(),
            Model = obj["model"]?.GetValue<string>(),
            Prefab = obj["prefab"]?.GetValue<string>(),
            CastShadows = obj["castShadows"]?.GetValue<bool>() ?? true,
        };

        if (obj["rotation"] is { } rotation) node.WrittenRotation = (rotation.DeepClone(), node.Rotation);

        if (obj["channels"] is JsonValue chVal && chVal.TryGetValue<string>(out var chStr))
            node.Channels = chStr;
        else if (obj["channels"] is not null)
            node.Extras["channels"] = obj["channels"]!.DeepClone();

        if (obj["tags"] is JsonArray tags)
            foreach (var t in tags)
                if (t is not null) node.Tags.Add(t.GetValue<string>());

        foreach (var (k, v) in obj)
        {
            node.Written.Add(k);
            if (KnownNodeKeys.Contains(k)) continue;
            node.Extras[k] = v?.DeepClone();
        }

        if (obj["children"] is JsonArray children)
            foreach (var child in children)
                if (child is JsonObject childObj) node.Children.Add(ParseNode(childObj));

        return node;
    }

    public string ToJson() => SourceJson.Write(ToJsonObject(), _source);

    private JsonObject ToJsonObject()
    {
        var root = new JsonObject();

        if (Assets.Count > 0)
        {
            var a = new JsonObject();
            foreach (var (k, v) in Assets) a[k] = v;
            root["assets"] = a;
        }

        if (Preload.Count > 0)
        {
            var p = new JsonObject();
            foreach (var (k, v) in Preload) p[k] = v;
            root["preload"] = p;
        }

        if (PhysicsMaterials is not null) root["physicsMaterials"] = PhysicsMaterials.DeepClone();
        if (Environment is not null) root["environment"] = Environment.DeepClone();

        var nodes = new JsonArray();
        foreach (var node in Nodes)
            nodes.Add(SerializeNode(node));
        root["nodes"] = nodes;

        return root;
    }

    internal static JsonObject SerializeNode(LevelNode node)
    {
        var obj = new JsonObject { ["name"] = node.Name };
        if (node.Position != Vector3.Zero || node.Written.Contains("position")) obj["position"] = PrefabDocument.WriteVec3(node.Position);
        if (node.Rotation != Quaternion.Identity || node.Written.Contains("rotation")) obj["rotation"] = WriteLevelRotation(node);
        if (node.Scale != Vector3.One || node.Written.Contains("scale")) obj["scale"] = PrefabDocument.WriteVec3(node.Scale);
        if (!string.IsNullOrEmpty(node.Mesh)) obj["mesh"] = node.Mesh;
        if (!string.IsNullOrEmpty(node.Material)) obj["material"] = node.Material;
        if (!string.IsNullOrEmpty(node.Model)) obj["model"] = node.Model;
        if (!string.IsNullOrEmpty(node.Prefab)) obj["prefab"] = node.Prefab;
        if (!node.CastShadows || node.Written.Contains("castShadows")) obj["castShadows"] = node.CastShadows;

        if (node.Extras.TryGetValue("channels", out var rawChannels) && rawChannels is not null)
            obj["channels"] = rawChannels.DeepClone();
        else if (!string.IsNullOrEmpty(node.Channels))
            obj["channels"] = node.Channels;

        if (node.Tags.Count > 0)
        {
            var tags = new JsonArray();
            foreach (var t in node.Tags) tags.Add(t);
            obj["tags"] = tags;
        }

        foreach (var (k, v) in node.Extras)
        {
            if (k.Equals("channels", StringComparison.OrdinalIgnoreCase)) continue;
            obj[k] = v?.DeepClone();
        }

        if (node.Children.Count > 0)
        {
            var children = new JsonArray();
            foreach (var c in node.Children) children.Add(SerializeNode(c));
            obj["children"] = children;
        }

        return obj;
    }

    public void Save(string? path = null)
    {
        var target = path ?? FilePath ?? throw new InvalidOperationException("No file path set for level save.");
        FilePath = Path.GetFullPath(target);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        _source = ToJson();
        File.WriteAllText(FilePath, _source);
        Dirty = false;
    }

    /// <summary>Every node, parents before their children.</summary>
    public IEnumerable<LevelNode> AllNodes()
    {
        var open = new Stack<LevelNode>(Nodes.AsEnumerable().Reverse());
        while (open.TryPop(out var node))
        {
            yield return node;
            foreach (var child in node.Children.AsEnumerable().Reverse()) open.Push(child);
        }
    }

    /// <summary>The ids of the nodes from the outermost to this one. Empty if there is no such node.</summary>
    public IReadOnlyList<string> PathTo(string id)
    {
        List<string> path = [];
        for (var node = FindNode(id, out var parent); node is not null; node = parent is null ? null : FindNode(parent.Id, out parent))
            path.Insert(0, node.Id);
        return path;
    }

    public LevelNode? FindNode(string id, out LevelNode? parent)
    {
        return FindIn(Nodes, null, id, out parent);

        static LevelNode? FindIn(List<LevelNode> list, LevelNode? owner, string target, out LevelNode? foundParent)
        {
            foreach (var n in list)
            {
                if (n.Id == target)
                {
                    foundParent = owner;
                    return n;
                }

                var deeper = FindIn(n.Children, n, target, out foundParent);
                if (deeper is not null) return deeper;
            }

            foundParent = null;
            return null;
        }
    }

    public (Vector3 Position, Quaternion Rotation, Vector3 Scale)? ComputeWorldTransform(string id)
    {
        var chain = new List<LevelNode>();
        if (!CollectChain(Nodes, id, chain)) return null;

        var pos = Vector3.Zero;
        var rot = Quaternion.Identity;
        var scale = Vector3.One;
        foreach (var n in chain)
        {
            pos += Vector3.Transform(n.Position * scale, rot);
            rot = Quaternion.Normalize(rot * n.Rotation);
            scale *= n.Scale;
        }

        return (pos, rot, scale);

        static bool CollectChain(List<LevelNode> list, string target, List<LevelNode> path)
        {
            foreach (var n in list)
            {
                path.Add(n);
                if (n.Id == target || CollectChain(n.Children, target, path)) return true;
                path.RemoveAt(path.Count - 1);
            }

            return false;
        }
    }

    public LevelNode AddNode(LevelNode? parent = null, string? name = null)
    {
        var node = new LevelNode { Name = name ?? "NewNode" };
        if (parent is not null) parent.Children.Add(node);
        else Nodes.Add(node);
        Dirty = true;
        return node;
    }

    public LevelNode? DuplicateNode(string id)
    {
        var src = FindNode(id, out var parent);
        if (src is null) return null;
        var copy = ParseNode(SerializeNode(src));
        copy.Name = src.Name + " Copy";
        if (parent is not null) parent.Children.Add(copy);
        else Nodes.Add(copy);
        Dirty = true;
        return copy;
    }

    public bool DeleteNode(string id)
    {
        var target = FindNode(id, out var parent);
        if (target is null) return false;
        var list = parent?.Children ?? Nodes;
        var removed = list.Remove(target);
        if (removed) Dirty = true;
        return removed;
    }

    /// <summary>In degrees as levels are written by hand, or as a quaternion where degrees would lose the rotation (straight up or down).</summary>
    private static JsonArray WriteLevelRotation(LevelNode node)
    {
        if (node.WrittenRotation is { Text: JsonArray text } written && written.Value == node.Rotation)
            return text.DeepClone().AsArray();
        var rotation = Quaternion.Normalize(node.Rotation);
        var euler = ComponentInspector.ToEulerDegrees(rotation);
        var degrees = PrefabDocument.WriteVec3(new Vector3(MathF.Round(euler.Y, 3), MathF.Round(euler.X, 3), MathF.Round(euler.Z, 3)));
        return MathF.Abs(Quaternion.Dot(ParseLevelRotation(degrees), rotation)) > 0.999999f
            ? degrees
            : PrefabDocument.WriteQuat(rotation);
    }

    /// <summary>Parses either <c>[yaw, pitch, roll]</c> degrees (LevelCooker convention) or <c>[x, y, z, w]</c> quaternion.</summary>
    private static Quaternion ParseLevelRotation(JsonNode? node)
    {
        if (node is not JsonArray arr) return Quaternion.Identity;
        if (arr.Count == 4) return PrefabDocument.ReadQuat(arr, Quaternion.Identity);
        if (arr.Count == 3)
        {
            var yaw = (arr[0]?.GetValue<f32>() ?? 0f) * (MathF.PI / 180f);
            var pitch = (arr[1]?.GetValue<f32>() ?? 0f) * (MathF.PI / 180f);
            var roll = (arr[2]?.GetValue<f32>() ?? 0f) * (MathF.PI / 180f);
            return Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(yaw, pitch, roll));
        }

        return Quaternion.Identity;
    }
}
