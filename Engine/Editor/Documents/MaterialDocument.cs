using System.Text.Json;
using System.Text.Json.Nodes;
using Engine.Editor.Assets;
using Engine.Editor.Workspace;
using Engine.Common.Core.Assets;
using Engine.Server.Core.Assets.Cooking;

namespace Engine.Editor.Documents;

/// <summary>A material file (<see cref="MaterialCooker"/>) as the editor has it: a base and what differs from it.</summary>
public sealed class MaterialDocument
{
    private static readonly JsonDocumentOptions ParseOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The file as last read or written.</summary>
    private string? _text;

    private DateTime _written;

    /// <exception cref="InvalidDataException">The file isn't a JSON object.</exception>
    public MaterialDocument(string path)
    {
        FilePath = Path.GetFullPath(path);
        Id = AssetPreviewResolver.MaterialId(FilePath);
        Read();
    }

    private MaterialDocument(string path, JsonObject source)
    {
        FilePath = Path.GetFullPath(path);
        Id = AssetPreviewResolver.MaterialId(FilePath);
        Source = source;
    }

    public string FilePath { get; }
    public string Name => Path.GetFileName(FilePath)[..^MaterialCooker.Suffix.Length];
    public string Directory => Path.GetDirectoryName(FilePath)!;

    /// <summary>What a cook of the file is called in the catalog.</summary>
    public AssetId Id { get; }

    public JsonObject Source { get; private set; } = [];
    public bool Dirty { get; private set; }

    /// <summary>Changes with <see cref="Source"/>.</summary>
    public i32 Revision { get; private set; }

    public UndoStack Undo { get; } = new();

    /// <summary>The material it starts from, relative to the file; null for a plain one.</summary>
    public string? Base => Source["base"] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

    /// <summary>Writes a new file that starts from another material.</summary>
    /// <param name="base">Relative to the new file.</param>
    public static MaterialDocument Create(string path, string? @base)
    {
        var document = new MaterialDocument(path, @base is null ? [] : new JsonObject { ["base"] = @base });
        System.IO.Directory.CreateDirectory(document.Directory);
        document.Save();
        return document;
    }

    /// <summary>Replaces the source as one step to undo; steps with the same key merge.</summary>
    public void Change(string label, JsonObject next, string mergeKey)
    {
        var previous = Source;
        Undo.Push(new DelegateCommand(label, () => Set(next), () => Set(previous), mergeKey));
    }

    private void Set(JsonObject source)
    {
        Source = source;
        Dirty = true;
        Revision++;
    }

    public void Save()
    {
        _text = SourceJson.Write(Source, _text);
        File.WriteAllText(FilePath, _text);
        _written = File.GetLastWriteTimeUtc(FilePath);
        Dirty = false;
    }

    /// <summary>Goes back to the file, without the steps to undo.</summary>
    /// <exception cref="InvalidDataException">The file isn't a JSON object.</exception>
    public void Revert()
    {
        Read();
        Undo.Clear();
        Dirty = false;
        Revision++;
    }

    /// <summary>Takes in a change by another program, unless there are changes here.</summary>
    /// <exception cref="InvalidDataException">The file isn't a JSON object.</exception>
    public void Refresh()
    {
        if (!Dirty && File.GetLastWriteTimeUtc(FilePath) != _written) Revert();
    }

    private void Read()
    {
        // Set first, so a file that can't be read is tried again only once it changes.
        _written = File.GetLastWriteTimeUtc(FilePath);
        try
        {
            var text = File.ReadAllText(FilePath);
            Source = JsonNode.Parse(text, documentOptions: ParseOptions) as JsonObject
                     ?? throw new InvalidDataException($"{FilePath} isn't a JSON object.");
            _text = text;
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{FilePath}: {e.Message}", e);
        }
    }
}
