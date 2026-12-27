using Engine.Common.Core.Assets;
using Engine.Common.Core.Networking.Rpc;
using MemoryPack;
using Xunit;

namespace Tests.Common.Networking;

public sealed partial class RpcMemoryPackWarmupTests
{
    [Fact]
    public void Generated_rpc_module_initializer_registers_message_and_array_formatters()
    {
        // Ensures Common's module initializer has executed before any connection opens.
        _ = RpcSystemDescriptors.Get<IAssetCatalogClient>();

        Assert.True(MemoryPackFormatterProvider.IsRegistered<AssetSummary>());
        Assert.True(MemoryPackFormatterProvider.IsRegistered<AssetSummary[]>());
        Assert.True(MemoryPackFormatterProvider.IsRegistered<AssetEntry>());
        Assert.True(MemoryPackFormatterProvider.IsRegistered<AssetEntry[]>());
        Assert.True(MemoryPackFormatterProvider.IsRegistered<AssetBlob>());
        Assert.True(MemoryPackFormatterProvider.IsRegistered<AssetBlob[]>());
    }

    [Fact]
    public void Warmup_register_populates_formatter_for_nested_and_array_types()
    {
        RpcMemoryPackWarmup.Register<WarmupSample>();
        RpcMemoryPackWarmup.Register<WarmupSample[]>();

        Assert.True(MemoryPackFormatterProvider.IsRegistered<WarmupSample>());
        Assert.True(MemoryPackFormatterProvider.IsRegistered<WarmupSample[]>());

        var payload = MemoryPackSerializer.Serialize<WarmupSample[]>([new WarmupSample("ok", [1, 2, 3])]);
        var decoded = MemoryPackSerializer.Deserialize<WarmupSample[]>(payload);
        Assert.NotNull(decoded);
        Assert.Single(decoded);
        Assert.Equal("ok", decoded[0].Name);
        Assert.Equal([1, 2, 3], decoded[0].Numbers);
    }

    [MemoryPackable]
    public sealed partial record WarmupSample(string Name, i32[] Numbers);
}
