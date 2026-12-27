using System.Diagnostics.CodeAnalysis;
using Engine.Editor.Assets;
using Engine.Client.Renderer.Resources;
using Engine.Common.Core.Assets;
using Engine.Server.Core.Assets.Cooking;

namespace Engine.Editor.Documents;

/// <summary>
/// The material files that open documents use or the material panel edits, shown in every world as they are here: a new
/// one needs no cook, and a change shows at once, also one of their pictures. Use from the UI thread, and
/// <see cref="Update"/> every frame.
/// </summary>
public sealed class MaterialLibrary(PreviewAssets assets, MaterialPreviews previews, MaterialTextures textures)
{
    private readonly Dictionary<string, MaterialDocument> _documents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<MaterialDocument, string> _problems = [];
    private readonly HashSet<MaterialTexture> _used = [];
    private readonly Dictionary<AssetId, string?> _sources = [];
    private (i32 Assets, i32 Documents)? _shown;

    public PreviewAssets Assets => assets;
    public MaterialTextures Textures => textures;

    /// <summary>The material in the panel; null for that of the selection.</summary>
    public MaterialDocument? Active { get; set; }

    public bool PanelOpen { get; set; }

    /// <summary>Opens the panel on the material of what is selected.</summary>
    public void ShowSelected() => (Active, PanelOpen) = (null, true);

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

    /// <summary>The materials whose changes are only here.</summary>
    public IEnumerable<MaterialDocument> Changed => _documents.Values.Where(document => document.Dirty);

    /// <summary>Writes every material file with changes. A cook reads the files, so it misses what isn't written.</summary>
    public void SaveChanged()
    {
        foreach (var document in Changed) document.Save();
    }

    /// <summary>Forgets all of them, with changes that weren't saved, and shows the catalog's again.</summary>
    public void Clear()
    {
        foreach (var document in _documents.Values) previews.Hide(document.Id);
        _documents.Clear();
        _problems.Clear();
        _sources.Clear();
        Active = null;
        _shown = null;
    }

    /// <summary><see cref="AssetPreviewResolver.Resolve"/>, showing the material files it comes across.</summary>
    /// <exception cref="InvalidDataException">The reference is a material file that can't be read.</exception>
    public AssetId Resolve(string reference, string? documentPath, IReadOnlyDictionary<string, string>? aliases) =>
        AssetPreviewResolver.MaterialFile(reference, documentPath, aliases) is { } file
            ? Open(file).Id
            : AssetPreviewResolver.Resolve(reference, documentPath, aliases, CatalogContains);

    /// <summary>What a material file in <paramref name="folder"/> would call a cooked one, or null if the project has no source of it.</summary>
    public string? SourceFrom(string folder, AssetId material, string name)
    {
        if (!_sources.TryGetValue(material, out var source))
            _sources[material] = source = AssetPreviewResolver.MaterialSource(material, name);
        if (source is null) return null;
        var part = source.IndexOf('#');
        var file = part < 0 ? source : source[..part];
        return Path.GetRelativePath(folder, file).Replace('\\', '/') + source[file.Length..];
    }

    /// <summary>Shows what changed since the last call.</summary>
    public void Update()
    {
        textures.Update();
        // Bases can be materials here too, and join the library while it is walked.
        var now = (assets.Version, _documents.Values.Sum(document => document.Revision + 1));
        if (_shown == now) return;
        _shown = now;
        _used.Clear();
        foreach (var document in _documents.Values.ToArray())
        {
            if (TryMake(document, out var data, out var problem)) previews.Show(document.Id, data);
            if (problem is null) _problems.Remove(document);
            else _problems[document] = problem;
        }

        textures.Follow(_used, CatalogContains);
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
    private MaterialData Make(MaterialDocument document, MaterialData start) => MaterialCooker.Apply(document.Source, start, (file, kind) =>
    {
        var id = AssetPreviewResolver.TextureId(file, document.FilePath, kind);
        _used.Add(new MaterialTexture(AssetPreviewResolver.SourceFile(file, document.FilePath), kind, id));
        return id;
    });
}
