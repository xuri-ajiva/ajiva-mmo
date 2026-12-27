using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text.Json.Nodes;
using Engine.Editor.EditorLayers.Widgets;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Assets.Generation;
using Engine.Common.Physics;
using Hexa.NET.ImGui;
using Engine.Server.Core.Assets.Cooking;

namespace Engine.Editor.Documents;

/// <summary>
/// Edits what a level node has besides its transform and references: light, volumes, physics, and components, which
/// make an entity of it. The defaults shown are those of <see cref="LevelCooker"/>.
/// </summary>
[RequiresUnreferencedCode("Reflects over registered ECS component structs for editor UI.")]
internal static class LevelNodeInspector
{

    private sealed record Feature(string Key, TreeIcon Icon, string Label, Func<JsonObject> Create, Func<LevelDocument, LevelNode, JsonObject, bool> Draw);

    private static readonly Feature[] Features =
    [
        new("physics", TreeIcon.Body, "Physics", () => new JsonObject { ["body"] = "static" }, DrawPhysics),
        new("light", TreeIcon.Light, "Point Light", () => new JsonObject
        {
            ["type"] = "point", ["color"] = PrefabDocument.WriteVec3(Vector3.One), ["intensity"] = 10f, ["radius"] = 10f,
        }, DrawLight),
        new("trigger", TreeIcon.Trigger, "Trigger / Physics Volume", () => new JsonObject { ["size"] = PrefabDocument.WriteVec3(new Vector3(4)) }, DrawTrigger),
        new("zone", TreeIcon.Zone, "Mood Zone", () => new JsonObject
        {
            ["size"] = PrefabDocument.WriteVec3(new Vector3(10, 6, 10)), ["blendDistance"] = 2f,
            ["fog"] = new JsonObject { ["enabled"] = true, ["density"] = 0.1f },
        }, DrawZone),
        new("probe", TreeIcon.Probe, "Reflection Probe", () => new JsonObject { ["size"] = PrefabDocument.WriteVec3(new Vector3(10, 6, 10)) }, DrawProbe),
    ];

    /// <summary>Draws every feature of the node and a list to add more. Returns whether anything changed.</summary>
    /// <param name="modelMeshes">What the node's model is made of, and how often each is in it.</param>
    public static bool Draw(LevelDocument doc, LevelNode node, IReadOnlyList<(string Mesh, i32 Count)> modelMeshes, AssetFields assets)
    {
        var changed = false;
        foreach (var feature in Features)
        {
            if (node.Extras.GetValueOrDefault(feature.Key) is not JsonObject source) continue;
            ImGui.PushID(feature.Key);
            if (JsonFields.RemovableHeader(feature.Icon, feature.Label, feature.Key, out var remove))
            {
                changed |= feature.Draw(doc, node, source);
                if (feature.Key == "physics" && modelMeshes.Count > 0) changed |= DrawDynamicMeshes(source, modelMeshes);
            }

            ImGui.PopID();
            if (remove) changed |= node.Extras.Remove(feature.Key);
        }

        changed |= DrawLevel(node, assets);
        changed |= DrawMarker(node);
        changed |= DrawComponents(node, assets);
        if (!ImGui.BeginCombo("##add_level_feature", "+ Add Feature")) return changed;
        foreach (var feature in Features)
        {
            if (node.Extras.ContainsKey(feature.Key) || !TreeIcons.Selectable(feature.Icon, feature.Label)) continue;
            node.Extras[feature.Key] = feature.Create();
            changed = true;
        }

        if (!node.Extras.ContainsKey(LevelNode.SubLevelKey) && TreeIcons.Selectable(TreeIcon.Level, "Level"))
        {
            node.Extras[LevelNode.SubLevelKey] = new JsonObject { ["level"] = "", ["embedded"] = true };
            changed = true;
        }

        if (!node.Extras.ContainsKey(LevelNode.SubLevelKey) && TreeIcons.Selectable(TreeIcon.Level, "Generated level"))
        {
            node.Extras[LevelNode.SubLevelKey] = new JsonObject { ["generator"] = LevelGenerators.All.First().Name, ["seed"] = 1 };
            changed = true;
        }

        if (!node.Extras.ContainsKey("marker") && TreeIcons.Selectable(TreeIcon.Marker, "Marker"))
        {
            node.Extras["marker"] = "player_spawn";
            changed = true;
        }

        var components = ComponentsKey(node);
        if (!node.Extras.ContainsKey(components) &&
            TreeIcons.Selectable(TreeIcon.Entity, components == "overrides" ? "Overrides of the prefab's components" : "Entity components"))
        {
            node.Extras[components] = new JsonObject();
            changed = true;
        }

        ImGui.EndCombo();
        return changed;
    }

    private static bool DrawPhysics(LevelDocument doc, LevelNode node, JsonObject physics)
    {
        var changed = JsonFields.Choice(physics, "body", "Body", PhysicsBodyKind.Static, name => name.ToLowerInvariant());
        var material = physics["material"] is JsonValue value && value.TryGetValue<string>(out var name) ? name : "";
        if (ImGui.BeginCombo("Material", material.Length == 0 ? "(none)" : material))
        {
            // Only those the level declares cook.
            if (ImGui.Selectable("(none)", material.Length == 0)) changed |= physics.Remove("material");
            foreach (var (declared, _) in doc.PhysicsMaterials ?? [])
            {
                if (!ImGui.Selectable(declared, declared == material)) continue;
                physics["material"] = declared;
                changed = true;
            }

            ImGui.EndCombo();
        }

        return changed | JsonFields.Checkbox(physics, "anchor", "Anchor", false);
    }

    /// <summary>Which of a model's meshes are bodies of their own instead of fixed geometry.</summary>
    private static bool DrawDynamicMeshes(JsonObject physics, IReadOnlyList<(string Mesh, i32 Count)> meshes)
    {
        if (physics["body"] is JsonValue body && body.TryGetValue<string>(out var kind) &&
            kind.Equals("dynamic", StringComparison.OrdinalIgnoreCase)) return false;

        ImGui.Text("Dynamic parts");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Each becomes a body that rests until something touches it.\nThey may overlap: they push each other apart then.");
        var dynamic = physics["dynamicMeshes"] as JsonObject;
        var changed = false;
        foreach (var (mesh, count) in meshes)
        {
            var on = dynamic?.ContainsKey(mesh) == true;
            if (ImGui.Checkbox($"{mesh} ({count})", ref on))
            {
                if (on) (dynamic ??= [])[mesh] = "wood";
                else dynamic!.Remove(mesh);
                changed = true;
            }

            if (!on) continue;
            ImGui.SameLine();
            ImGui.SetNextItemWidth(120);
            changed |= JsonFields.Choice(dynamic!, mesh, "", SurfaceMaterial.Wood, name => name.ToLowerInvariant());
        }

        if (!changed) return false;
        if (dynamic!.Count == 0) physics.Remove("dynamicMeshes");
        else if (dynamic.Parent is null) physics["dynamicMeshes"] = dynamic;
        return true;
    }

    private static bool DrawLight(LevelDocument doc, LevelNode node, JsonObject light)
    {
        var changed = JsonFields.Choice(light, "type", "Kind", LevelLightKind.Point) |
                      JsonFields.Color(light, "color", "Color", Vector3.One) |
                      JsonFields.Drag(light, "intensity", "Intensity", 3, 0.1f, 0, 5000) |
                      JsonFields.Drag(light, "radius", "Radius", 10, 0.1f, 0.1f, 500) |
                      JsonFields.Drag(light, "size", "Size", 0, 0.01f, 0, 10) |
                      JsonFields.Slider(light, "highlights", "Highlights", 1, 0, 1, "%.2f") |
                      JsonFields.Checkbox(light, "castShadows", "Casts shadows", true) |
                      JsonFields.Drag(light, "shadowBlur", "Shadow blur", 0, 0.001f, 0, 1);
        if (string.Equals((string?)light["type"], nameof(LevelLightKind.Spot), StringComparison.OrdinalIgnoreCase))
            changed |= JsonFields.Slider(light, "innerAngle", "Full up to", 0, 0, 90, "%.0f deg") |
                       JsonFields.Slider(light, "outerAngle", "None from", 45, 0, 90, "%.0f deg");
        var motion = light["motion"] as JsonObject;
        var moves = motion is not null;
        if (ImGui.Checkbox("Moves or flickers", ref moves))
        {
            if (moves) light["motion"] = motion = new JsonObject { ["kind"] = "flicker", ["intensityAmplitude"] = 0.2f };
            else light.Remove("motion");
            changed = true;
        }

        if (!moves || motion is null) return changed;
        ImGui.Indent();
        ImGui.PushID("motion");
        changed |= JsonFields.Choice(motion, "kind", "Kind", LevelLightMotionKind.None, name => name.ToLowerInvariant()) |
                   JsonFields.Drag(motion, "radius", "Radius", 0, 0.05f, 0, 100) |
                   JsonFields.Drag(motion, "speed", "Speed", 1, 0.02f, -50, 50) |
                   JsonFields.Drag(motion, "phase", "Phase", 0, 0.02f, -10, 10) |
                   JsonFields.Drag(motion, "bobAmplitude", "Bob", 0, 0.02f, 0, 100) |
                   JsonFields.Slider(motion, "intensityAmplitude", "Flicker", 0, 0, 1, "%.2f");
        ImGui.PopID();
        ImGui.Unindent();
        return changed;
    }

    private static bool DrawTrigger(LevelDocument doc, LevelNode node, JsonObject trigger)
    {
        // A volume that is a mood zone too has the zone's size unless it says otherwise.
        var size = PrefabDocument.ReadVec3((node.Extras.GetValueOrDefault("zone") as JsonObject)?["size"], new Vector3(4));
        return JsonFields.Vector(trigger, "size", "Size", size, 0.1f, 0.1f, 5000) |
               JsonFields.Vector(trigger, "gravity", "Gravity", new Vector3(0, -9.81f, 0), 0.1f) |
               JsonFields.Vector(trigger, "wind", "Wind", Vector3.Zero, 0.1f) |
               JsonFields.Drag(trigger, "drag", "Drag", 0, 0.02f, 0, 20) |
               JsonFields.Checkbox(trigger, "delete", "Deletes entities", false) |
               JsonFields.Integer(trigger, "priority", "Priority", 0, -100, 100);
    }

    private static bool DrawZone(LevelDocument doc, LevelNode node, JsonObject zone)
    {
        var changed = JsonFields.Vector(zone, "size", "Size", new Vector3(10, 6, 10), 0.1f, 0.1f, 5000) |
                      JsonFields.Drag(zone, "blendDistance", "Blend distance", 2, 0.05f, 0, 100) |
                      JsonFields.Integer(zone, "priority", "Priority", 0, -100, 100);
        ImGui.TextDisabled("Inside, it replaces:");
        return changed | EnvironmentInspector.Draw(zone["environment"] as JsonObject ?? zone);
    }

    private static bool DrawProbe(LevelDocument doc, LevelNode node, JsonObject probe) =>
        JsonFields.Vector(probe, "size", "Size", new Vector3(10, 6, 10), 0.1f, 0.5f, 500) |
        JsonFields.Drag(probe, "blendDistance", "Blend distance", 1, 0.05f, 0, 100) |
        JsonFields.Integer(probe, "priority", "Priority", 0, -100, 100) |
        JsonFields.Checkbox(probe, "skipsInside", "Leaves out what is inside", false);

    /// <summary>Another level that the node puts into this one.</summary>
    private static bool DrawLevel(LevelNode node, AssetFields assets)
    {
        if (node.SubLevel is not { } level) return false;
        ImGui.PushID(LevelNode.SubLevelKey);
        var changed = false;
        if (JsonFields.RemovableHeader(TreeIcon.Level, "Level", LevelNode.SubLevelKey, out var remove))
        {
            var embedded = level["embedded"] is JsonValue value && value.TryGetValue<bool>(out var always) && always;
            var generated = level.ContainsKey("generator");
            var reference = node.SubLevelReference ?? "";
            if (generated) changed |= GeneratorInspector.Draw(level, assets);
            else if (AssetField.Draw("Level", ref reference, AssetType.Level, "Drop a level here.", assets, picked => level["level"] = picked))
            {
                level["level"] = reference;
                changed = true;
            }

            if (assets.OpenLevel is { } open && node.SubLevelReference is not null)
            {
                if (ImGui.SmallButton("Open level")) open(node);
                ImGui.SetItemTooltip("Edit the level in a tab of its own");
            }

            if (ImGui.Checkbox("Always there", ref embedded))
            {
                if (embedded) level["embedded"] = true;
                else level.Remove("embedded");
                changed = true;
            }

            ImGui.SetItemTooltip("On: a part of this level, such as a room of a house.\nOff: loaded when someone comes near, such as a city.");
            if (!embedded)
            {
                // What is generated knows how far it reaches.
                if (!generated)
                    changed |= JsonFields.Vector(level, "boundsMin", "From", LevelCooker.DefaultSubLevelMin, 0.5f) |
                               JsonFields.Vector(level, "boundsMax", "To", LevelCooker.DefaultSubLevelMax, 0.5f);
                changed |= JsonFields.Drag(level, "loadDistance", "Load within", LevelCooker.DefaultLoadDistance, 1, 1, 10000);
                var loads = JsonFields.Number(level["loadDistance"], LevelCooker.DefaultLoadDistance);
                changed |= JsonFields.Drag(level, "unloadDistance", "Unload beyond", loads * 1.2f, 1, loads, 12000);
            }
        }

        ImGui.PopID();
        return changed | (remove && node.Extras.Remove(LevelNode.SubLevelKey));
    }

    private static bool DrawMarker(LevelNode node)
    {
        if (node.Extras.GetValueOrDefault("marker") is not JsonValue value || !value.TryGetValue<string>(out var role)) return false;
        var changed = false;
        if (JsonFields.RemovableHeader(TreeIcon.Marker, "Marker", "marker", out var remove) && ImGui.InputText("Role", ref role, 64) && role.Length > 0)
        {
            node.Extras["marker"] = role;
            changed = true;
        }

        return changed | (remove && node.Extras.Remove("marker"));
    }

    /// <summary>Of a prefab, components replace its own; without one, they are all the entity has.</summary>
    private static string ComponentsKey(LevelNode node) =>
        !string.IsNullOrEmpty(node.Prefab) && !node.Extras.ContainsKey("components") ? "overrides" : "components";

    private static bool DrawComponents(LevelNode node, AssetFields assets)
    {
        var key = ComponentsKey(node);
        if (node.Extras.GetValueOrDefault(key) is not JsonObject source) return false;
        ImGui.PushID(key);
        var changed = false;
        var open = JsonFields.RemovableHeader(TreeIcon.Entity, key == "overrides" ? "Prefab overrides" : "Entity", key, out var remove);
        if (open)
        {
            ImGui.Indent();
            var components = source.Where(pair => pair.Value is JsonObject)
                .ToDictionary(pair => pair.Key, pair => (JsonObject)pair.Value!, StringComparer.OrdinalIgnoreCase);
            if (ComponentInspector.Draw(components, assets))
            {
                foreach (var name in source.Select(pair => pair.Key).ToArray())
                    if (!components.ContainsKey(name)) source.Remove(name);
                foreach (var (name, component) in components)
                    if (!source.ContainsKey(name)) source[name] = component;
                changed = true;
            }

            ImGui.Unindent();
        }

        ImGui.PopID();
        return changed | (remove && node.Extras.Remove(key));
    }
}
