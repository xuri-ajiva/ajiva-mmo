using System.Text.Json;
using System.Text.Json.Nodes;
using Client.Editor.Documents;
using Client.Editor.Workspace;
using Common.Assets;
using Xunit;

namespace Client.Editor.Tests;

public sealed class MaterialLibraryTests : IDisposable
{
    private static readonly string Shapes = Path.Combine(EditorPaths.FindResourcesRoot(), "Props", "shapes.obj").Replace('\\', '/');

    private readonly string _folder = Directory.CreateTempSubdirectory("ajiva-materials-").FullName;
    private readonly PreviewKit _kit = new();
    private readonly MaterialLibrary _materials;

    public MaterialLibraryTests() => _materials = new MaterialLibrary(_kit.Assets, _kit.Previews) { CatalogContains = _kit.Contains };

    public void Dispose()
    {
        _kit.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task An_unpublished_material_shows_its_base_with_the_changes_as_they_are_made()
    {
        var brass = (await CookedAsync("Brass")).Data;
        var document = _materials.Create(Path.Combine(_folder, "wet.material.json"), $"{Shapes}#material/Brass");
        _materials.Update();
        Assert.Equal(brass, Shown(document));

        document.Change("Roughness", new JsonObject { ["base"] = document.Base, ["roughness"] = 0.05f }, "roughness");
        _materials.Update();
        Assert.Equal(brass with { RoughnessFactor = 0.05f }, Shown(document));

        document.Undo.Undo();
        _materials.Update();
        Assert.Equal(brass, Shown(document));
    }

    [Fact]
    public async Task A_mistake_keeps_the_last_good_material_and_is_reported()
    {
        await CookedAsync("Brass");
        var document = _materials.Create(Path.Combine(_folder, "wet.material.json"), $"{Shapes}#material/Brass");
        _materials.Update();
        var before = Shown(document);

        document.Change("Color", new JsonObject { ["baseColor"] = new JsonArray(1, 1) }, "color");
        _materials.Update();
        Assert.Equal(before, Shown(document));
        Assert.Contains("baseColor", _materials.ProblemOf(document));
    }

    [Fact]
    public async Task A_model_node_lists_its_materials_and_can_replace_one()
    {
        var level = LevelDocument.Parse($$"""
            { "nodes": [ { "name": "Shapes", "model": {{JsonSerializer.Serialize(Shapes)}} } ] }
            """, PreviewKit.LevelPath);
        var preview = new LevelShadowSync(_kit.World, _kit.Assets, _materials);
        await LoadAsync(() =>
        {
            preview.Sync(level, _kit.Contains);
            return Slots().Count == 3;
        });

        var pearl = Slots().Single(slot => slot.Name == "Pearl");
        Assert.Equal($"{Shapes}#material/Pearl", pearl.Reference);
        var file = _materials.Create(Path.Combine(_folder, "dull.material.json"), pearl.ReferenceFrom(_folder));
        pearl.Assign(file.FilePath);
        preview.Sync(level, _kit.Contains);

        var shown = preview.EntitiesOf(level.Nodes[0].Id).Select(entity => _kit.World.World.Renderable.Get(entity).Material).ToArray();
        Assert.Contains(file.Id, shown);
        Assert.DoesNotContain(AssetId.FromKey("resources/props/shapes/material/Pearl"), shown);
        Assert.Equal(file.FilePath, Slots().Single(slot => slot.Name == "Pearl").File);

        IReadOnlyList<MaterialSlot> Slots() => MaterialSlot.Of(level, level.Nodes[0], _kit.Assets, _kit.Contains, () => { });
    }

    private MaterialData Shown(MaterialDocument document)
    {
        Assert.True(_kit.Previews.TryGet(document.Id, out var data));
        return data;
    }

    private async Task<Client.Editor.Assets.CookedMaterial> CookedAsync(string name)
    {
        var id = AssetId.FromKey($"resources/props/shapes/material/{name}");
        await LoadAsync(() => _kit.Assets.Material(id, out _) is not null);
        return _kit.Assets.Material(id, out _)!;
    }

    private async Task LoadAsync(Func<bool> done)
    {
        while (true)
        {
            var version = _kit.Assets.Version;
            if (done()) return;
            await _kit.LoadedAsync(version);
        }
    }
}
