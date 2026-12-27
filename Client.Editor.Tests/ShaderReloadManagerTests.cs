using Client.Editor.Shaders;
using Client.Renderer.Tests;
using Client.Wgsl;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Client.Editor.Tests;

/// <summary>On a copy of a few shader files, since the tests edit them.</summary>
public sealed class ShaderReloadManagerTests : IDisposable
{
    private const string Shaders = "Client.Renderer/Wgsl/";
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

    private ShaderReloadManager Create(TestGpu gpu)
    {
        _folder.Copy(ShaderCompilerTests.RepositoryRoot, Shader, Import, Shaders + "FogUniforms.wgsl.cs", OtherShader, NotImported,
            "Common/GlobalUsings.cs");
        return new ShaderReloadManager(new HostingEnvironment { ContentRootPath = Path.Combine(_folder.Path, "Client") },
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
