using System.Text.Json;
using System.Text.Json.Nodes;
using Client.Editor.Assets;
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

    public MaterialLibraryTests() => _materials = new MaterialLibrary(_kit.Assets, _kit.Previews, _kit.Textures) { CatalogContains = _kit.Contains };

    public void Dispose()
    {
        _kit.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task Clearing_gives_up_changes_and_shows_the_catalog_again()
    {
        await CookedAsync("Brass");
        var path = Path.Combine(_folder, "wet.material.json");
        var document = _materials.Create(path, $"{Shapes}#material/Brass");
        document.Save();
        document.Change("Roughness", new JsonObject { ["base"] = document.Base, ["roughness"] = 0.05f }, "roughness");
        _materials.Update();
        Assert.True(_kit.Previews.TryGet(document.Id, out _));

        _materials.Clear();
        Assert.False(_kit.Previews.TryGet(document.Id, out _));
        Assert.Empty(_materials.Changed);
        Assert.False(_materials.Open(path).Source.ContainsKey("roughness"));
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
    public void SaveChanged_writes_the_edits_a_cook_would_miss()
    {
        var path = Path.Combine(_folder, "glow.material.json");
        var document = _materials.Create(path, null);
        document.Change("Strength", new JsonObject { ["emissiveStrength"] = 4 }, "emissiveStrength");
        Assert.DoesNotContain("emissiveStrength", File.ReadAllText(path));

        _materials.SaveChanged();

        Assert.False(document.Dirty);
        Assert.Contains("emissiveStrength", File.ReadAllText(path));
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

    [Fact]
    public async Task A_picture_shows_without_a_publish_and_follows_its_file()
    {
        var picture = Path.Combine(_folder, "red.tga");
        Save(255, 0, 0);
        var document = _materials.Create(Path.Combine(_folder, "wall.material.json"), null);
        document.Change("Texture", new JsonObject { ["baseColorTexture"] = "red.tga" }, "texture");
        _materials.Update();
        await _kit.Textures.IdleAsync();

        var texture = Shown(document).BaseColorTexture.Texture;
        var red = _kit.Previews.Texture(texture);
        Assert.NotNull(red);
        Assert.Null(_kit.Textures.StatusOf(texture));

        Save(0, 0, 255);
        File.SetLastWriteTimeUtc(picture, DateTime.UtcNow.AddMinutes(1));
        await _kit.Textures.IdleAsync();
        Assert.NotEqual(red.Blobs[0].Hash, _kit.Previews.Texture(texture)!.Blobs[0].Hash);

        document.Change("Texture", new JsonObject { ["baseColorTexture"] = "gone.tga" }, "other");
        _materials.Update();
        await _kit.Textures.IdleAsync();
        Assert.Null(_kit.Previews.Texture(texture));
        Assert.Contains("does not exist", _kit.Textures.StatusOf(Shown(document).BaseColorTexture.Texture));

        void Save(u8 red, u8 green, u8 blue)
        {
            // An uncompressed TGA of 4x4 pixels, 24 bits each.
            u8[] header = [0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 4, 0, 4, 0, 24, 0];
            File.WriteAllBytes(picture, [.. header, .. Enumerable.Repeat<u8[]>([blue, green, red], 16).SelectMany(pixel => pixel)]);
        }
    }

    [Fact]
    public async Task A_cooked_material_leads_back_to_the_model_it_came_from()
    {
        var brass = await CookedAsync("Brass");
        var source = AssetPreviewResolver.MaterialSource(AssetId.FromKey("resources/props/shapes/material/Brass"), brass.Name);
        Assert.Equal(Path.GetFullPath(Shapes) + "#material/Brass", source);
        Assert.Null(AssetPreviewResolver.MaterialSource(AssetId.FromKey("elsewhere"), "Brass"));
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
