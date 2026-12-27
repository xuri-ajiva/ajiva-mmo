using Engine.Common.Core.Networking.Link.Auth;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Tests.Common.Networking;

public sealed class LocalClusterKeyTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"ajiva-key-{Guid.NewGuid():N}");
    private string KeyFile => Path.Combine(_folder, "key");

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void GetOrCreate_GivesEveryoneTheSameKey_AlsoAtTheSameTime()
    {
        var keys = new string[16];
        Parallel.For(0, keys.Length, i => keys[i] = LocalClusterKey.GetOrCreate(KeyFile));

        Assert.Single(keys.Distinct());
        Assert.Single(Directory.GetFiles(_folder));
        LinkTokenSigner.FromSecret(keys[0]); // Throws if it is too short.
    }

    [Theory]
    [InlineData(true, "quic://localhost:7779", null)]
    [InlineData(true, "quic://127.0.0.1:7779", "quic://localhost:8888")]
    [InlineData(false, "quic://localhost:7779", "quic://game.example:8888")]
    [InlineData(false, null, null)]
    public void UseLocalClusterKey_OnlyForThisComputer(bool used, string? assets, string? manager)
    {
        var key = LocalClusterKey.GetOrCreate(KeyFile);
        var configuration = new ConfigurationManager();

        LocalClusterKey.UseLocalClusterKey(configuration, KeyFile, assets, manager);

        Assert.Equal(used ? key : null, configuration[LinkTokenSigner.ConfigurationKey]);
    }

    [Fact]
    public void UseLocalClusterKey_LeavesAGivenKeyAlone()
    {
        LocalClusterKey.GetOrCreate(KeyFile);
        var configuration = new ConfigurationManager { [LinkTokenSigner.ConfigurationKey] = "given" };

        LocalClusterKey.UseLocalClusterKey(configuration, KeyFile, "quic://localhost:7779");

        Assert.Equal("given", configuration[LinkTokenSigner.ConfigurationKey]);
    }
}
