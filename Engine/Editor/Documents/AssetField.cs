using System.Diagnostics;
using System.Numerics;
using Engine.Editor.Assets;
using Engine.Editor.EditorLayers.Widgets;
using Engine.Common.Core.Assets;
using Hexa.NET.ImGui;

namespace Engine.Editor.Documents;

/// <summary>What the fields of a document or an entity need to know to show and take assets.</summary>
/// <param name="DocumentPath">What file references start from; null for a document without a file and for live entities.</param>
/// <param name="UnsavedFolder">The resources folder in which a document of this kind is saved.</param>
/// <param name="Changed">Called when a dialog changed something later.</param>
internal sealed record AssetFields(string? DocumentPath, string UnsavedFolder, AssetBrowserWidgets Catalog, Action Changed)
{
    /// <summary>The document's aliases, if it can have some.</summary>
    public LevelDocument? Level { get; init; }

    /// <summary>Shows the material in the material panel; without it there is no button for that.</summary>
    public Action? OpenMaterial { get; init; }

    /// <summary>Opens the level that a node puts into its own; without it there is no button for that.</summary>
    public Action<LevelNode>? OpenLevel { get; init; }

    /// <summary>Whether assets of the catalog stay what they are: a live entity needs one that is published, not its file.</summary>
    public bool OfCatalog { get; init; }

    /// <summary>What the document writes down for something dropped on it.</summary>
    public string Dropped(string dropped, AssetType type) => Listed(DroppedAsset.ReferenceFrom(DocumentPath, UnsavedFolder,
        OfCatalog ? dropped : DroppedAsset.FileOf(dropped, type, Catalog.NameOf)));

    /// <summary>The reference, by way of the level's list of assets if there is one.</summary>
    public string Listed(string reference) =>
        Level is null ? reference : DroppedAsset.ThroughAlias(Level, reference, Catalog.NameOf);
}

/// <summary>
/// A field that names an asset: typed, dropped, or picked from a model. It is red while something can't work with what
/// is in it, and says what.
/// </summary>
internal static class AssetField
{
    private static readonly Vector4 BrokenFrame = new(0.45f, 0.1f, 0.1f, 1);
    private static readonly Vector4 BrokenText = new(1f, 0.45f, 0.35f, 1f);
    private static readonly Vector4 WaitingText = new(1f, 0.78f, 0.25f, 1f);

    /// <summary>Looking for a file that isn't there searches the whole project, so not every frame.</summary>
    private static readonly TimeSpan LookAgain = TimeSpan.FromSeconds(1);

    private static readonly Dictionary<(string? Document, string Reference), (i64 At, Note? Note)> Notes = [];

    private readonly record struct Note(string Text, bool Broken);

    /// <summary>Returns whether <paramref name="reference"/> changed now; a dialog calls <paramref name="set"/> later.</summary>
    /// <param name="required">What doesn't work while it is empty, or null if it may be.</param>
    /// <param name="setMaterial">Takes the material that goes with a mesh picked from a model.</param>
    /// <param name="alternative">Another type that can be dropped on it.</param>
    public static bool Draw(string label, ref string reference, AssetType type, string? required, AssetFields fields,
        Action<string> set, Action<string>? setMaterial = null, AssetType alternative = AssetType.None)
    {
        var note = NoteOn(reference, required, fields);
        if (note is { Broken: true }) ImGui.PushStyleColor(ImGuiCol.FrameBg, BrokenFrame);
        ImGui.SetNextItemWidth(MathF.Max(100, ImGui.GetContentRegionAvail().X - 150));
        var edited = ImGui.InputText(label, ref reference, 256);
        if (note is { Broken: true }) ImGui.PopStyleColor();

        var took = type;
        if (!EditorDragDrop.TryAccept(type, out var dropped) && alternative != AssetType.None && EditorDragDrop.TryAccept(alternative, out dropped))
            took = alternative;
        if (dropped is { Length: > 0 })
        {
            if (took is AssetType.Mesh or AssetType.Material && ModelPartPicker.IsRawModelReference(dropped))
            {
                EditorDragDrop.PendingModelPick = new(dropped, took, fields.DocumentPath,
                    Path.Combine(Workspace.EditorPaths.FindContentRoot(), fields.UnsavedFolder), picked =>
                    {
                        set(fields.Listed(picked));
                        fields.Changed();
                    }, setMaterial is null ? null : material => setMaterial(fields.Listed(material)));
            }
            else
            {
                reference = fields.Dropped(dropped, took);
                edited = true;
            }
        }

        ImGui.SameLine();
        if (ImGui.SmallButton($"...##browse_{label}")) EditorDragDrop.PendingCatalogFilter = type;
        ImGui.SetItemTooltip($"Browse {type} assets in Catalog");
        if (type == AssetType.Material && fields.OpenMaterial is not null)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton($"Open##{label}")) fields.OpenMaterial();
            ImGui.SetItemTooltip("Look at it and change it in the Material panel");
        }

        if (note is { } shown)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, shown.Broken ? BrokenText : WaitingText);
            ImGui.TextWrapped(shown.Text);
            ImGui.PopStyleColor();
        }
        else if (AssetPreviewResolver.TryParseDirectId(reference, out var id) && fields.Catalog.NameOf(id) is { } name)
            ImGui.TextDisabled(name);

        return edited;
    }

    private static Note? NoteOn(string reference, string? required, AssetFields fields)
    {
        if (string.IsNullOrWhiteSpace(reference)) return required is null ? null : new Note(required, true);
        if (fields.Catalog.CatalogRevision == 0) return null; // nothing is known yet

        // An alias can be pointed somewhere else, so what is remembered goes by what it stands for.
        var expanded = AssetPreviewResolver.ExpandAlias(reference.TrimStart(), fields.Level?.Assets);
        var key = (fields.DocumentPath, expanded);
        if (Notes.TryGetValue(key, out var known) && Stopwatch.GetElapsedTime(known.At) < LookAgain) return known.Note;
        if (Notes.Count > 256) Notes.Clear();
        var note = Look(expanded, fields);
        Notes[key] = (Stopwatch.GetTimestamp(), note);
        return note;
    }

    private static Note? Look(string reference, AssetFields fields)
    {
        if (reference.StartsWith('@')) return new Note($"The level's assets have no {reference}.", true);
        if (fields.Catalog.ContainsAsset(AssetPreviewResolver.Resolve(reference, fields.DocumentPath, null, fields.Catalog.ContainsAsset)))
            return null;
        if (AssetPreviewResolver.TryParseDirectId(reference, out _)) return new Note("The catalog has no such asset.", true);

        // Prefab and level files and whole models have other keys than what names them, so only their files count.
        var file = AssetPreviewResolver.SourceFile(reference, fields.DocumentPath);
        if (!File.Exists(file)) return new Note($"There is neither a file nor an asset {reference}.", true);
        return reference.Contains('#') ? new Note("Not cooked yet: Cook & Publish shows it.", false) : null;
    }
}
