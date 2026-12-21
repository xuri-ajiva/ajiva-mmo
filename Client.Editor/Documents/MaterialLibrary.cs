using System.Diagnostics.CodeAnalysis;
using Client.Editor.Assets;
using Client.Renderer.Resources;
using Common.Assets;
using Server.Common.Assets.Cooking;

namespace Client.Editor.Documents;

/// <summary>
/// The material files that open documents use or the material panel edits, shown in every world as they are here: a new
/// one needs no cook, and a change shows at once. Only textures have to be in the catalog. Use from the UI thread, and
/// <see cref="Update"/> every frame.
/// </summary>
public sealed class MaterialLibrary(PreviewAssets assets, MaterialPreviews previews)
{
    private readonly Dictionary<string, MaterialDocument> _documents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<MaterialDocument, string> _problems = [];
    private (i32 Assets, i32 Documents)? _shown;

    /// <summary>The material in the panel.</summary>
    public MaterialDocument? Active { get; set; }

    public bool PanelOpen { get; set; }

    /// <summary>Tells which of the names a model part may have been cooked under is in the catalog.</summary>
    public Func<AssetId, bool>? CatalogContains { get; set; }

    /// <summary>Why a material wouldn't cook or its base isn't there, or null.</summary>
    public string? ProblemOf(MaterialDocument document) => _problems.GetValueOrDefault(document);

    /// <summary>The document of a material file, reading it when it is new or changed on disk.</summary>
    /// <exception cref="InvalidDataException">The file can't be read as a material.</exception>
    public MaterialDocument Open(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new InvalidDataException($"Material {full} does not exist.");
        if (_documents.TryGetValue(full, out var document)) document.Refresh();
        else _documents[full] = document = new MaterialDocument(full);
        return document;
    }

    /// <summary>Writes a new material file and shows it.</summary>
    public MaterialDocument Create(string path, string? @base)
    {
        var document = MaterialDocument.Create(path, @base);
        return _documents[document.FilePath] = document;
    }

    /// <summary><see cref="AssetPreviewResolver.Resolve"/>, showing the material files it comes across.</summary>
    /// <exception cref="InvalidDataException">The reference is a material file that can't be read.</exception>
    public AssetId Resolve(string reference, string? documentPath, IReadOnlyDictionary<string, string>? aliases) =>
        AssetPreviewResolver.MaterialFile(reference, documentPath, aliases) is { } file
            ? Open(file).Id
            : AssetPreviewResolver.Resolve(reference, documentPath, aliases, CatalogContains);

    /// <summary>Shows what changed since the last call.</summary>
    public void Update()
    {
        // Bases can be materials here too, and join the library while it is walked.
        var now = (assets.Version, _documents.Values.Sum(document => document.Revision + 1));
        if (_shown == now) return;
        _shown = now;
        foreach (var document in _documents.Values.ToArray())
        {
            if (TryMake(document, out var data, out var problem)) previews.Show(document.Id, data);
            if (problem is null) _problems.Remove(document);
            else _problems[document] = problem;
        }
    }

    /// <summary>What a document's base looks like, for the values it doesn't change.</summary>
    /// <returns>Null while the base loads, or if it can't be.</returns>
    public MaterialData? BaseOf(MaterialDocument document, out string? problem) => BaseOf(document, [], out problem);

    private MaterialData? BaseOf(MaterialDocument document, HashSet<MaterialDocument> above, out string? problem)
    {
        problem = null;
        if (document.Base is not { } reference) return MaterialCooker.Plain;
        if (!above.Add(document))
        {
            problem = $"{document.Name} is its own base.";
            return null;
        }

        if (AssetPreviewResolver.MaterialFile(reference, document.FilePath) is not { } file)
            return assets.Material(AssetPreviewResolver.Resolve(reference, document.FilePath, catalogContains: CatalogContains), out problem)?.Data;
        try
        {
            var parent = Open(file);
            return BaseOf(parent, above, out problem) is { } data ? Make(parent, data) : null;
        }
        catch (InvalidDataException e)
        {
            problem = e.Message;
            return null;
        }
    }

    private bool TryMake(MaterialDocument document, [NotNullWhen(true)] out MaterialData? data, out string? problem)
    {
        data = null;
        try
        {
            if (BaseOf(document, [], out problem) is not { } start) return false;
            data = Make(document, start);
            return true;
        }
        catch (InvalidDataException e)
        {
            problem = e.Message;
            return false;
        }
    }

    /// <exception cref="InvalidDataException">The material would not cook.</exception>
    private static MaterialData Make(MaterialDocument document, MaterialData start) =>
        MaterialCooker.Apply(document.Source, start, (file, kind) => AssetPreviewResolver.TextureId(file, document.FilePath, kind));
}
