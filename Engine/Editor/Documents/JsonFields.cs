using System.Numerics;
using System.Text.Json.Nodes;
using Engine.Editor.EditorLayers.Widgets;
using Hexa.NET.ImGui;

namespace Engine.Editor.Documents;

/// <summary>
/// ImGui fields that edit members of a <see cref="JsonObject"/> in a source file. A member that isn't there shows what
/// the cooker would use instead, and a right click takes one out again. Each returns whether it changed the object.
/// </summary>
internal static class JsonFields
{
    public static bool Drag(JsonObject source, string key, string label, f32 fallback, f32 speed, f32 min = 0, f32 max = 0,
        string format = "%.3f")
    {
        var value = Number(source[key], fallback);
        var changed = ImGui.DragFloat(Label(source, key, label), ref value, speed, min, max, format);
        if (changed) source[key] = value;
        return changed | Resettable(source, key);
    }

    public static bool Slider(JsonObject source, string key, string label, f32 fallback, f32 min, f32 max, string format)
    {
        var value = Number(source[key], fallback);
        var changed = ImGui.SliderFloat(Label(source, key, label), ref value, min, max, format);
        if (changed) source[key] = value;
        return changed | Resettable(source, key);
    }

    public static bool Integer(JsonObject source, string key, string label, i32 fallback, i32 min = 0, i32 max = 0)
    {
        var value = (i32)Number(source[key], fallback);
        var changed = ImGui.DragInt(Label(source, key, label), ref value, 0.1f, min, max);
        if (changed) source[key] = value;
        return changed | Resettable(source, key);
    }

    public static bool Checkbox(JsonObject source, string key, string label, bool fallback)
    {
        var value = source[key] is JsonValue json && json.TryGetValue<bool>(out var set) ? set : fallback;
        var changed = ImGui.Checkbox(Label(source, key, label), ref value);
        if (changed) source[key] = value;
        return changed | Resettable(source, key);
    }

    public static bool Vector(JsonObject source, string key, string label, Vector3 fallback, f32 speed, f32 min = 0, f32 max = 0)
    {
        var value = PrefabDocument.ReadVec3(source[key], fallback);
        var changed = ImGui.DragFloat3(Label(source, key, label), ref value, speed, min, max);
        if (changed) source[key] = PrefabDocument.WriteVec3(value);
        return changed | Resettable(source, key);
    }

    public static bool Color(JsonObject source, string key, string label, Vector3 fallback)
    {
        var value = PrefabDocument.ReadVec3(source[key], fallback);
        var changed = ImGui.ColorEdit3(Label(source, key, label), ref value, ImGuiColorEditFlags.Float);
        if (changed) source[key] = PrefabDocument.WriteVec3(value);
        return changed | Resettable(source, key);
    }

    /// <summary>A color with its opacity, which the file may leave out.</summary>
    public static bool ColorAlpha(JsonObject source, string key, string label, Vector4 fallback)
    {
        var value = source[key] is JsonArray { Count: 3 or 4 } written
            ? new Vector4(Number(written[0], 0), Number(written[1], 0), Number(written[2], 0), written.Count == 4 ? Number(written[3], 1) : 1)
            : fallback;
        var changed = ImGui.ColorEdit4(Label(source, key, label), ref value, ImGuiColorEditFlags.Float | ImGuiColorEditFlags.AlphaPreviewHalf);
        if (changed) source[key] = new JsonArray(value.X, value.Y, value.Z, value.W);
        return changed | Resettable(source, key);
    }

    /// <param name="write">How the file spells a value; the cooker ignores case.</param>
    public static bool Choice<T>(JsonObject source, string key, string label, T fallback, Func<string, string>? write = null)
        where T : struct, Enum
    {
        var names = Enum.GetNames<T>();
        var current = source[key] is JsonValue json && json.TryGetValue<string>(out var text) ? text : fallback.ToString();
        var index = Math.Max(0, Array.FindIndex(names, name => name.Equals(current, StringComparison.OrdinalIgnoreCase)));
        var changed = ImGui.Combo(Label(source, key, label), ref index, names, names.Length);
        if (changed) source[key] = write is null ? names[index] : write(names[index]);
        return changed | Resettable(source, key);
    }

    /// <summary>A header with a button that removes what is under it.</summary>
    /// <returns>Whether it is open.</returns>
    public static bool RemovableHeader(TreeIcon icon, string label, string id, out bool remove)
    {
        ImGui.SetNextItemAllowOverlap();
        var right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        var open = TreeIcons.Header(icon, $"{label}###{id}", ImGuiTreeNodeFlags.DefaultOpen | ImGuiTreeNodeFlags.AllowOverlap);
        ImGui.SameLine(right - ImGui.CalcTextSize("Remove").X - ImGui.GetStyle().FramePadding.X * 2);
        remove = ImGui.SmallButton($"Remove##{id}");
        return open;
    }

    /// <summary>A number however it is written; <c>GetValue</c> insists on the type it was made with.</summary>
    public static f32 Number(JsonNode? node, f32 fallback) => node is JsonValue value
        ? value.TryGetValue<f32>(out var single) ? single
        : value.TryGetValue<i32>(out var integer) ? integer
        : value.TryGetValue<f64>(out var precise) ? (f32)precise : fallback
        : fallback;

    /// <summary>The key is the id, so labels can repeat and change.</summary>
    private static string Label(JsonObject source, string key, string label) =>
        source.ContainsKey(key) ? $"{label}###{key}" : $"{label} (default)###{key}";

    private static bool Resettable(JsonObject source, string key)
    {
        if (!source.ContainsKey(key) || !ImGui.BeginPopupContextItem($"reset_{key}")) return false;
        var reset = ImGui.Selectable("Use the default");
        ImGui.EndPopup();
        return reset && source.Remove(key);
    }
}
