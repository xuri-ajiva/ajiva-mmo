using Engine.Editor;
using Engine.Editor.Shaders;
using Tests.Client.Renderer;
using Engine.Client.Renderer.Wgsl;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests.Editor;

/// <summary>On a copy of a few shader files, since the tests edit them.</summary>
public sealed class ShaderReloadManagerTests : IDisposable
{
    private const string Shaders = "Engine/Client/Renderer/Wgsl/";
    private const string Shader = Shaders + "FogIntegrateShader.wgsl.cs", Import = Shaders + "FogCommon.wgsl.cs";
    private const string OtherShader = Shaders + "NearestDepthShader.wgsl.cs", NotImported = Shaders + "ShaderCommon.wgsl.cs";

    private readonly TemporaryFolder _folder = new();
    private readonly Listener _listener = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task ReloadChanged_SwapsInWhatChangedSinceTheBuild()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var manager = Create(gpu);

        Assert.Empty(await ReloadAsync(manager));
        Assert.Equal(0, _listener.Reloads);

        Edit(Import, "growth = 5.0f", "growth = 4.0f");
        Assert.Empty(await ReloadAsync(manager));
        var reloaded = manager.GetCurrentShader<IFogIntegrateShader>();
        Assert.Contains("growth = 4.0f", reloaded.ShaderSource);
        Assert.Equal(new FogIntegrateShader().InterfaceHash, reloaded.InterfaceHash);
        Assert.IsType<NearestDepthShader>(manager.GetCurrentShader<INearestDepthShader>());
        Assert.Equal(1, _listener.Reloads);

        Assert.Empty(await ReloadAsync(manager));
        Assert.Equal(1, _listener.Reloads);
    }

    [Fact]
    public async Task ReloadChanged_ReportsABrokenShaderUntilItIsFixed()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var manager = Create(gpu);

        Edit(Import, "growth = 5.0f", "growth = five");
        for (var i = 0; i < 2; i++)
            Assert.Equal("FogIntegrateShader", Assert.Single(await ReloadAsync(manager)).ShaderName);
        Assert.IsType<FogIntegrateShader>(manager.GetCurrentShader<IFogIntegrateShader>());

        Edit(Import, "growth = five", "growth = 5.0f");
        Assert.Empty(await ReloadAsync(manager));
    }

    [Fact]
    public async Task ReloadChanged_UsesANewImportAsItIsOnDisk()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var manager = Create(gpu);

        Edit(NotImported, "roughness + 1.0f", "roughness + 3.0f");
        Edit(Shader, "[WgslImport(typeof(FogCommon))]", "[WgslImport(typeof(FogCommon))]\n[WgslImport(typeof(ShaderCommon))]");
        Assert.Empty(await ReloadAsync(manager));

        Assert.Contains("roughness + 3.0f", manager.GetCurrentShader<IFogIntegrateShader>().ShaderSource);
    }

    [Fact]
    public async Task Service_SeesAFileThatIsSavedByReplacingIt()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var manager = Create(gpu);
        await manager.StartAsync(TestContext.Current.CancellationToken);

        var path = Path.Combine(_folder.Path, Shader);
        File.WriteAllText(path + ".new", File.ReadAllText(path) + "// Changed");
        File.Move(path + ".new", path, overwrite: true);

        await UntilAsync(() => _listener.Reloads == 1);
        await manager.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Service_HandsOutNewObjectsAfterHotReload()
    {
        await using var gpu = await TestGpu.StartAsync();
        using var manager = Create(gpu);
        await manager.StartAsync(TestContext.Current.CancellationToken);
        var before = manager.GetCurrentShader<INearestDepthShader>();

        HotReload.UpdateApplication([typeof(NearestDepthShader)]);
        HotReload.UpdateApplication([typeof(ShaderReloadManager)]);

        await UntilAsync(() => manager.GetCurrentShader<INearestDepthShader>() != before);
        await manager.StopAsync(TestContext.Current.CancellationToken);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (!condition()) await Task.Delay(20, timeout.Token);
    }

    private ShaderReloadManager Create(TestGpu gpu)
    {
        _folder.Copy(ShaderCompilerTests.RepositoryRoot, Shader, Import, Shaders + "FogUniforms.wgsl.cs", OtherShader, NotImported,
            "Engine/GlobalUsings.cs");
        return new ShaderReloadManager(new HostingEnvironment { ContentRootPath = Path.Combine(_folder.Path, "Data") },
            gpu.ContextHost, NullLogger<ShaderReloadManager>.Instance, _listener);
    }

    private void Edit(string file, string old, string now)
    {
        var path = Path.Combine(_folder.Path, file);
        var text = File.ReadAllText(path);
        Assert.Contains(old, text);
        File.WriteAllText(path, text.Replace(old, now));
    }

    private static Task<IReadOnlyList<ShaderValidationResult>> ReloadAsync(ShaderReloadManager manager) =>
        manager.ReloadChangedAsync(0, TestContext.Current.CancellationToken);

    private sealed class Listener : IShaderReloadListener
    {
        public i32 Reloads { get; private set; }

        public void OnShaderReloaded(IReadOnlyList<IWgslShader> shaders, i64 changedAt) => Reloads++;
    }
}
