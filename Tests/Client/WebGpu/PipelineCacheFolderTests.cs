using Engine.Client.WebGpu;
using System.Text;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.WebGpu;

public sealed class PipelineCacheFolderTests : IDisposable
{
    private const string Shader = "@compute @workgroup_size(1) fn main() {}";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"ajiva-pipelines-{Guid.NewGuid():N}");
    private readonly ListLogger<GpuContext> _logger = new();

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void Load_ReturnsWhatWasStored()
    {
        var cache = new PipelineCacheFolder(_folder, _logger);
        cache.Store("a"u8, [1, 2, 3]);
        cache.Store("a"u8, [4, 5]);

        var value = new byte[cache.Load("a"u8, [])];

        Assert.Equal(2, cache.Load("a"u8, value));
        Assert.Equal([4, 5], value);
        Assert.Equal(0, cache.Load("b"u8, []));
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public void Store_OfTheSameEntryAtTheSameTime_KeepsItWithoutAWarning()
    {
        var cache = new PipelineCacheFolder(_folder, _logger);

        Parallel.For(0, 500, _ => cache.Store("a"u8, new byte[1000]));

        Assert.Equal(1000, cache.Load("a"u8, new byte[1000]));
        Assert.Empty(_logger.Entries.Where(entry => entry.Level >= LogLevel.Warning));
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public void Trim_RemovesTheLeastRecentlyUsed()
    {
        var cache = new PipelineCacheFolder(_folder, _logger);
        foreach (var key in (string[])["old", "used", "new"]) cache.Store(Encoding.UTF8.GetBytes(key), new byte[10]);
        foreach (var file in Directory.GetFiles(_folder)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
        cache.Load("used"u8, new byte[10]);
        cache.Store("new"u8, new byte[10]);

        cache.Trim(20);

        Assert.Equal(0, cache.Load("old"u8, []));
        Assert.Equal(10, cache.Load("used"u8, []));
        Assert.Equal(10, cache.Load("new"u8, []));
    }

    [Fact]
    public async Task Context_FillsTheFolder_AndSurvivesDamagedEntries()
    {
        var options = new GpuOptions { BreakOnGpuError = false, PipelineCacheFolder = _folder };
        await CreatePipelineAsync(options);
        var files = Directory.GetFiles(_folder);
        Assert.NotEmpty(files);
        foreach (var file in files) File.WriteAllBytes(file, new byte[100]);

        await CreatePipelineAsync(options);

        Assert.All(Directory.GetFiles(_folder), file => Assert.NotEqual(new byte[100], File.ReadAllBytes(file)));
    }

    private async Task CreatePipelineAsync(GpuOptions options)
    {
        GpuContext context;
        try
        {
            context = await GpuContext.CreateAsync(options, _logger, cancellationToken: TestContext.Current.CancellationToken);
        }
        catch (GpuUnavailableException e)
        {
            Assert.Skip(e.Message);
            return;
        }

        using (context)
        {
            using var module = context.Device.CreateShaderModuleWGSL(new() { Code = Shader });
            using var pipeline = context.Device.CreateComputePipelineSync(new ComputePipelineDescriptor
            {
                Layout = null,
                Compute = new ComputeState { Module = module, EntryPoint = "main" },
            });
            Assert.False(context.IsLost);
        }
    }
}
