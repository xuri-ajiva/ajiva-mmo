using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Xunit;

namespace Tests.Common.Networking;

[RpcSystem("tests.limits.small", 1, MaxPayloadBytes = 1024, SendBufferBytes = 64 * 1024)]
public interface ISmallPayload : IRpcSystem
{
    void Data(ReadOnlySpan<u8> bytes);
}

[RpcSystem("tests.limits.default", 1)]
public interface IDefaultPayload : IRpcSystem
{
    void Data(ReadOnlySpan<u8> bytes);
}

public sealed class LinkSystemLimitsTests
{
    private readonly IRpcSystemDescriptor _small = RpcSystemDescriptors.Get<ISmallPayload>();
    private readonly IRpcSystemDescriptor _default = RpcSystemDescriptors.Get<IDefaultPayload>();

    [Fact]
    public void Descriptors_carry_the_limits_from_the_attribute()
    {
        Assert.Equal(1024, _small.MaxPayloadBytes);
        Assert.Equal(64 * 1024, _small.SendBufferBytes);
        Assert.Equal(RpcLimits.DefaultMaxPayloadBytes, _default.MaxPayloadBytes);
        Assert.Equal(0, _default.SendBufferBytes);
    }

    [Fact]
    public async Task Each_system_enforces_its_own_payload_limit()
    {
        using var timeout = LinkTestPeer.TestDeadline();
        var small = new Receiver();
        var large = new Receiver();
        var server = new LinkTestPeer([], []);
        var client = new LinkTestPeer([new(_small), new(_default)], []);
        var served = new LinkServedSystems();
        served.AddPerConnection(_small, LinkRole.Public, gated: false, _ => small);
        served.AddPerConnection(_default, LinkRole.Public, gated: false, _ => large);
        await LinkTestPeer.ConnectAsync(client.Link, server.Link,
            new(served, new(), LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator()), timeout.Token);
        server.Link.PollContinuously(server);

        try
        {
            var tooLarge = new u8[2000];
            Assert.Throws<RpcException>(() => client.GetProxy<ISmallPayload>().Data(tooLarge));

            client.GetProxy<ISmallPayload>().Data(new u8[1000]);
            client.GetProxy<IDefaultPayload>().Data(tooLarge);

            Assert.Equal(1000, await small.Received.Task.WaitAsync(timeout.Token));
            Assert.Equal(2000, await large.Received.Task.WaitAsync(timeout.Token));
            Assert.False(client.Link.IsClosed);
        }
        finally
        {
            await client.Link.DisposeAsync();
            await server.Link.DisposeAsync();
        }
    }

    private sealed class Receiver : ISmallPayload, IDefaultPayload
    {
        public TaskCompletionSource<i32> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Data(ReadOnlySpan<u8> bytes) => Received.TrySetResult(bytes.Length);
    }
}
