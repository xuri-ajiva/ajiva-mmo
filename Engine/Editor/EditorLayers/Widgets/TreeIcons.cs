using Engine.Client.Renderer.ClientCommon;
using System.Numerics;
using Engine.Editor.Documents;
using Engine.Common.Core.Ecs;
using Hexa.NET.ImGui;

namespace Engine.Editor.EditorLayers.Widgets;

/// <summary>What a row of a tree or a part of the inspector stands for; it has an icon each.</summary>
public enum TreeIcon : u8
{
    Group,
    Entity,
    Mesh,
    Model,
    Prefab,
    Body,
    Light,
    Emitter,
    Animated,
    Player,
    Structure,
    Piece,
    Zone,
    Trigger,
    Probe,
    Marker,
    Script,
    Level,
    Place,
    Turn,
    Size,
    Motion,
    Health,
    Network,
}

/// <summary>Small coloured icons for the scene trees and the inspector, drawn as shapes so that they need no icon font.</summary>
public static class TreeIcons
{
    /// <summary>Goes in front of a row's text to leave room for its icon.</summary>
    public static string Room
    {
        get
        {
            var spaces = (i32)MathF.Ceiling((ImGui.GetFontSize() + 3) / MathF.Max(ImGui.CalcTextSize(" ").X, 1));
            if (field?.Length != spaces) field = new string(' ', spaces);
            return field;
        }
    }

    /// <summary>What an entity is first of all, for someone who looks for it in a list.</summary>
    public static TreeIcon Of(NClientEcsWorld ecs, EntityId entity)
    {
        var bodies = ecs.Store<RigidBody>();
        if (ecs.IsOwnEntity(entity) || (bodies.TryGet(entity, out var body) && body.Shape == ColliderShape.Capsule)) return TreeIcon.Player;
        if (ecs.Store<Destructible>().Has(entity)) return TreeIcon.Structure;
        if (ecs.Store<LoosePart>().Has(entity)) return TreeIcon.Piece;
        if (ecs.Emitter.Has(entity)) return TreeIcon.Emitter;
        if (ecs.PointLight.Has(entity)) return TreeIcon.Light;
        if (ecs.Animator.Has(entity)) return TreeIcon.Animated;
        if (bodies.Has(entity)) return TreeIcon.Body;
        return ecs.Renderable.Has(entity) ? TreeIcon.Mesh : TreeIcon.Entity;
    }

    /// <summary>The same for an entity in a document, by the names of its components.</summary>
    public static TreeIcon Of(PrefabNode node, bool hasChildren) => !string.IsNullOrEmpty(node.Prefab)
        ? TreeIcon.Prefab
        : OfComponents(node.Components.Keys) ?? (hasChildren ? TreeIcon.Group : TreeIcon.Entity);

    public static TreeIcon Of(LevelNode node)
    {
        if (!string.IsNullOrEmpty(node.Prefab)) return TreeIcon.Prefab;
        if (!string.IsNullOrEmpty(node.Model)) return TreeIcon.Model;
        if (node.SubLevel is not null) return TreeIcon.Level;
        if (node.Extras.ContainsKey("light")) return TreeIcon.Light;
        if (node.Extras.ContainsKey("zone")) return TreeIcon.Zone;
        if (node.Extras.ContainsKey("trigger")) return TreeIcon.Trigger;
        if (node.Extras.ContainsKey("probe")) return TreeIcon.Probe;
        if (node.Extras.GetValueOrDefault("components") is System.Text.Json.Nodes.JsonObject components &&
            OfComponents(components.Select(component => component.Key)) is { } icon) return icon;
        if (!string.IsNullOrEmpty(node.Mesh)) return TreeIcon.Mesh;
        if (node.Extras.ContainsKey("script")) return TreeIcon.Script;
        if (node.Extras.ContainsKey("marker")) return TreeIcon.Marker;
        return node.Children.Count > 0 ? TreeIcon.Group : TreeIcon.Entity;
    }

    private static TreeIcon? OfComponents(IEnumerable<string> names)
    {
        var components = names.Select(name => name[(name.LastIndexOf('.') + 1)..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (components.Contains(nameof(PlayerInput))) return TreeIcon.Player;
        if (components.Contains(nameof(Destructible))) return TreeIcon.Structure;
        if (components.Contains(nameof(Emitter))) return TreeIcon.Emitter;
        if (components.Contains(nameof(PointLight))) return TreeIcon.Light;
        if (components.Contains(nameof(Animator))) return TreeIcon.Animated;
        if (components.Contains(nameof(RigidBody))) return TreeIcon.Body;
        return components.Contains(nameof(Renderable)) ? TreeIcon.Mesh : null;
    }

    /// <summary>The icon of a component, by the name of its type.</summary>
    public static TreeIcon OfComponent(string name) => name[(name.LastIndexOf('.') + 1)..] switch
    {
        nameof(Position) => TreeIcon.Place,
        nameof(Rotation) => TreeIcon.Turn,
        nameof(Scale) => TreeIcon.Size,
        nameof(Velocity) => TreeIcon.Motion,
        nameof(Health) => TreeIcon.Health,
        nameof(PhysicsBody) => TreeIcon.Body,
        nameof(LoosePart) => TreeIcon.Piece,
        var other => OfComponents([other]) ?? TreeIcon.Entity,
    };

    /// <summary>A collapsing header with an icon in front of its text.</summary>
    public static bool Header(TreeIcon icon, string label, ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.None)
    {
        // Where ImGui puts the text of a framed tree node.
        var text = ImGui.GetCursorScreenPos().X + ImGui.GetFontSize() + ImGui.GetStyle().FramePadding.X * 3;
        var open = ImGui.CollapsingHeader($"{Room}{label}", flags);
        OnItem(icon, text - ImGui.GetItemRectMin().X);
        return open;
    }

    /// <summary>A line of a list with an icon in front of its text.</summary>
    public static bool Selectable(TreeIcon icon, string label)
    {
        var chosen = ImGui.Selectable($"{Room}{label}");
        OnSelectable(icon);
        return chosen;
    }

    /// <summary>Puts the icon on the tree node drawn last, whose text starts with <see cref="Room"/>.</summary>
    public static void OnTreeNode(TreeIcon icon) => OnItem(icon, ImGui.GetTreeNodeToLabelSpacing());

    /// <summary>Puts the icon on the selectable drawn last, whose text starts with <see cref="Room"/>.</summary>
    public static void OnSelectable(TreeIcon icon) => OnItem(icon, MathF.Floor(ImGui.GetStyle().ItemSpacing.X / 2));

    private static void OnItem(TreeIcon icon, f32 left)
    {
        if (!ImGui.IsItemVisible()) return;
        var (min, max, size) = (ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), ImGui.GetFontSize());
        Draw(ImGui.GetWindowDrawList(), icon, new Vector2(min.X + left, (min.Y + max.Y - size) / 2), size);
    }

    /// <summary>What the icon stands for, and its colour.</summary>
    private static Vector3 ColorOf(TreeIcon icon) => icon switch
    {
        TreeIcon.Group => new(0.72f, 0.68f, 0.55f),
        TreeIcon.Mesh => new(0.45f, 0.7f, 1f),
        TreeIcon.Model => new(0.35f, 0.85f, 0.95f),
        TreeIcon.Prefab => new(0.65f, 0.6f, 1f),
        TreeIcon.Body => new(1f, 0.62f, 0.3f),
        TreeIcon.Light => new(1f, 0.87f, 0.35f),
        TreeIcon.Emitter => new(1f, 0.5f, 0.75f),
        TreeIcon.Animated => new(0.5f, 0.9f, 0.5f),
        TreeIcon.Player => new(0.35f, 0.95f, 0.8f),
        TreeIcon.Structure => new(0.9f, 0.75f, 0.55f),
        TreeIcon.Piece => new(0.8f, 0.55f, 0.35f),
        TreeIcon.Zone => new(0.75f, 0.5f, 0.95f),
        TreeIcon.Trigger => new(1f, 0.42f, 0.38f),
        TreeIcon.Probe => new(0.55f, 0.85f, 0.85f),
        TreeIcon.Marker => new(0.95f, 0.45f, 0.55f),
        TreeIcon.Script => new(0.6f, 0.9f, 0.65f),
        TreeIcon.Level => new(0.55f, 0.75f, 0.55f),
        TreeIcon.Place => new(0.95f, 0.45f, 0.4f),
        TreeIcon.Turn => new(0.45f, 0.85f, 0.45f),
        TreeIcon.Size => new(0.4f, 0.65f, 1f),
        TreeIcon.Motion => new(0.95f, 0.8f, 0.4f),
        TreeIcon.Health => new(1f, 0.35f, 0.45f),
        TreeIcon.Network => new(0.6f, 0.75f, 0.9f),
        _ => new(0.65f, 0.65f, 0.7f),
    };

    private static void Draw(ImDrawListPtr list, TreeIcon icon, Vector2 at, f32 size)
    {
        var rgb = ColorOf(icon);
        var line = ImGui.ColorConvertFloat4ToU32(new Vector4(rgb, 1));
        var fill = ImGui.ColorConvertFloat4ToU32(new Vector4(rgb, 0.4f));
        var width = MathF.Max(1.2f, size / 12);

        switch (icon)
        {
            case TreeIcon.Group:
                Box(0.1f, 0.3f, 0.9f, 0.82f, fill, line);
                Lines((0.1f, 0.3f), (0.1f, 0.18f), (0.42f, 0.18f), (0.52f, 0.3f));
                break;
            case TreeIcon.Mesh:
                Cube(0.5f, 0.5f, 0.42f);
                break;
            case TreeIcon.Model:
                Cube(0.5f, 0.3f, 0.26f);
                Cube(0.27f, 0.69f, 0.26f);
                Cube(0.73f, 0.69f, 0.26f);
                break;
            case TreeIcon.Prefab:
                Box(0.1f, 0.1f, 0.65f, 0.65f, 0, line);
                Box(0.35f, 0.35f, 0.9f, 0.9f, fill, line);
                break;
            case TreeIcon.Body:
                Box(0.22f, 0.08f, 0.78f, 0.6f, fill, line);
                Lines((0.5f, 0.66f), (0.5f, 0.92f));
                Lines((0.34f, 0.78f), (0.5f, 0.94f), (0.66f, 0.78f));
                break;
            case TreeIcon.Light:
                list.AddCircleFilled(P(0.5f, 0.5f), size * 0.22f, line);
                for (var ray = 0; ray < 8; ray++)
                {
                    var (sin, cos) = MathF.SinCos(MathF.Tau * ray / 8);
                    Lines((0.5f + cos * 0.32f, 0.5f + sin * 0.32f), (0.5f + cos * 0.46f, 0.5f + sin * 0.46f));
                }

                break;
            case TreeIcon.Emitter:
                foreach (var (x, y, radius) in ((f32, f32, f32)[])[(0.5f, 0.86f, 0.09f), (0.36f, 0.6f, 0.08f), (0.62f, 0.56f, 0.09f),
                             (0.2f, 0.34f, 0.06f), (0.48f, 0.3f, 0.07f), (0.8f, 0.28f, 0.06f), (0.62f, 0.1f, 0.05f)])
                    list.AddCircleFilled(P(x, y), size * radius, line);
                break;
            case TreeIcon.Animated:
                list.AddTriangleFilled(P(0.24f, 0.12f), P(0.9f, 0.5f), P(0.24f, 0.88f), line);
                break;
            case TreeIcon.Player:
                list.AddCircleFilled(P(0.5f, 0.28f), size * 0.19f, line);
                Box(0.2f, 0.54f, 0.8f, 0.94f, line, line, 0.22f);
                break;
            case TreeIcon.Structure:
                Box(0.2f, 0.45f, 0.8f, 0.92f, fill, line);
                list.AddTriangleFilled(P(0.06f, 0.5f), P(0.5f, 0.08f), P(0.94f, 0.5f), line);
                break;
            case TreeIcon.Piece:
                list.AddQuadFilled(P(0.12f, 0.62f), P(0.42f, 0.12f), P(0.9f, 0.4f), P(0.6f, 0.9f), fill);
                Lines((0.12f, 0.62f), (0.42f, 0.12f), (0.9f, 0.4f), (0.6f, 0.9f), (0.12f, 0.62f), (0.55f, 0.48f), (0.9f, 0.4f));
                break;
            case TreeIcon.Zone:
                list.AddCircleFilled(P(0.5f, 0.5f), size * 0.42f, fill);
                list.AddCircle(P(0.5f, 0.5f), size * 0.42f, line, 0, width);
                break;
            case TreeIcon.Trigger:
                Box(0.1f, 0.1f, 0.9f, 0.9f, 0, line);
                list.AddQuadFilled(P(0.58f, 0.18f), P(0.3f, 0.56f), P(0.42f, 0.84f), P(0.7f, 0.44f), line);
                break;
            case TreeIcon.Probe:
                list.AddCircle(P(0.5f, 0.5f), size * 0.42f, line, 0, width);
                list.AddCircleFilled(P(0.38f, 0.36f), size * 0.12f, line);
                break;
            case TreeIcon.Marker:
                Lines((0.25f, 0.08f), (0.25f, 0.94f));
                list.AddTriangleFilled(P(0.25f, 0.08f), P(0.88f, 0.3f), P(0.25f, 0.54f), line);
                break;
            case TreeIcon.Script:
                Lines((0.32f, 0.24f), (0.08f, 0.5f), (0.32f, 0.76f));
                Lines((0.68f, 0.24f), (0.92f, 0.5f), (0.68f, 0.76f));
                Lines((0.58f, 0.18f), (0.42f, 0.82f));
                break;
            case TreeIcon.Level:
                list.AddTriangleFilled(P(0.02f, 0.86f), P(0.38f, 0.2f), P(0.72f, 0.86f), fill);
                Lines((0.02f, 0.86f), (0.38f, 0.2f), (0.72f, 0.86f));
                list.AddTriangleFilled(P(0.46f, 0.86f), P(0.72f, 0.42f), P(0.98f, 0.86f), line);
                break;
            case TreeIcon.Place:
                Lines((0.5f, 0.06f), (0.5f, 0.94f));
                Lines((0.06f, 0.5f), (0.94f, 0.5f));
                Lines((0.36f, 0.2f), (0.5f, 0.06f), (0.64f, 0.2f));
                Lines((0.36f, 0.8f), (0.5f, 0.94f), (0.64f, 0.8f));
                Lines((0.2f, 0.36f), (0.06f, 0.5f), (0.2f, 0.64f));
                Lines((0.8f, 0.36f), (0.94f, 0.5f), (0.8f, 0.64f));
                break;
            case TreeIcon.Turn:
                list.PathArcTo(P(0.5f, 0.5f), size * 0.36f, 0.3f, MathF.Tau - 0.7f);
                list.PathStroke(line, ImDrawFlags.None, width);
                list.AddTriangleFilled(P(0.6f, 0.3f), P(0.96f, 0.36f), P(0.86f, 0.02f), line);
                break;
            case TreeIcon.Size:
                Lines((0.12f, 0.88f), (0.88f, 0.12f));
                Lines((0.54f, 0.12f), (0.88f, 0.12f), (0.88f, 0.46f));
                Box(0.1f, 0.56f, 0.44f, 0.9f, fill, line);
                break;
            case TreeIcon.Motion:
                Lines((0.08f, 0.5f), (0.9f, 0.5f));
                Lines((0.6f, 0.2f), (0.9f, 0.5f), (0.6f, 0.8f));
                Lines((0.08f, 0.26f), (0.4f, 0.26f));
                Lines((0.08f, 0.74f), (0.4f, 0.74f));
                break;
            case TreeIcon.Health:
                list.AddRectFilled(P(0.38f, 0.1f), P(0.62f, 0.9f), line);
                list.AddRectFilled(P(0.1f, 0.38f), P(0.9f, 0.62f), line);
                break;
            case TreeIcon.Network:
                Lines((0.2f, 0.78f), (0.5f, 0.22f), (0.8f, 0.78f), (0.2f, 0.78f));
                foreach (var (x, y) in ((f32, f32)[])[(0.5f, 0.2f), (0.2f, 0.78f), (0.8f, 0.78f)]) list.AddCircleFilled(P(x, y), size * 0.15f, line);
                break;
            default:
                list.AddCircle(P(0.5f, 0.5f), size * 0.2f, line, 0, width);
                break;
        }

        Vector2 P(f32 x, f32 y) => at + new Vector2(x, y) * size;

        void Lines(params ReadOnlySpan<(f32 X, f32 Y)> points)
        {
            for (var i = 1; i < points.Length; i++)
                list.AddLine(P(points[i - 1].X, points[i - 1].Y), P(points[i].X, points[i].Y), line, width);
        }

        void Box(f32 left, f32 top, f32 right, f32 bottom, u32 inside, u32 outside, f32 rounding = 0.08f)
        {
            if (inside != 0) list.AddRectFilled(P(left, top), P(right, bottom), inside, rounding * size);
            list.AddRect(P(left, top), P(right, bottom), outside, rounding * size, ImDrawFlags.None, width);
        }

        // Seen from above a corner: a hexagon, and the three edges that meet in its middle.
        void Cube(f32 x, f32 y, f32 radius)
        {
            var (half, side) = (radius / 2, radius * 0.87f);
            list.AddQuadFilled(P(x, y - radius), P(x + side, y - half), P(x, y), P(x - side, y - half), fill);
            Lines((x, y - radius), (x + side, y - half), (x + side, y + half), (x, y + radius), (x - side, y + half),
                (x - side, y - half), (x, y - radius));
            Lines((x - side, y - half), (x, y), (x + side, y - half));
            Lines((x, y), (x, y + radius));
        }
    }
}
