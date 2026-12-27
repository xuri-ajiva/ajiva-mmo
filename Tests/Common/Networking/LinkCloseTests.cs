using System.Diagnostics;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Xunit;

namespace Tests.Common.Networking;

[RpcSystem("tests.close.first", 1)]
public interface ICloseFirst : IRpcSystem
{
    void Hello(i32 value);
}

[RpcSystem("tests.close.second", 1)]
public interface ICloseSecond : IRpcSystem
{
    void Hello(i32 value);
}

[RpcSystem("tests.close.third", 1)]
public interface ICloseThird : IRpcSystem
{
    void Hello(i32 value);
}

public sealed class LinkCloseTests
{
    /// <summary>The mux transport's wait for the peer to finish reading after our Close (its GracefulCloseTimeout).</summary>
    private static readonly TimeSpan PeerGrace = TimeSpan.FromSeconds(2);

    private readonly IRpcSystemDescriptor _first = RpcSystemDescriptors.Get<ICloseFirst>();
    private readonly IRpcSystemDescriptor _second = RpcSystemDescriptors.Get<ICloseSecond>();
    private readonly IRpcSystemDescriptor _third = RpcSystemDescriptors.Get<ICloseThird>();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Closing_does_not_wait_for_each_inbound_stream_while_the_peer_stays_open(bool continuous)
    {
        using var timeout = LinkTestPeer.TestDeadline();
        var token = timeout.Token;
        var receiver = new Receiver();
        var server = new LinkTestPeer([], []);
        // The client never closes its side, like an unresponsive peer.
        var client = new LinkTestPeer([new(_first), new(_second), new(_third)], [], closeWithPeer: false);
        var served = new LinkServedSystems();
        foreach (var system in new[] { _first, _second, _third })
            served.AddPerConnection(system, LinkRole.Public, gated: false, _ => receiver);
        await LinkTestPeer.ConnectAsync(client.Link, server.Link,
            new(served, new(), LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator()), token);

        try
        {
            if (continuous) server.Link.PollContinuously(server);
            client.GetProxy<ICloseFirst>().Hello(1);
            client.GetProxy<ICloseSecond>().Hello(2);
            client.GetProxy<ICloseThird>().Hello(3);
            // Every inbound stream is bound once its call was dispatched.
            while (receiver.Count < 3)
            {
                if (!continuous) server.Link.Poll(server);
                await Task.Delay(10, token);
            }

            var watch = Stopwatch.StartNew();
            await server.Link.CloseAsync().WaitAsync(token);
            watch.Stop();

            // The peer read our Close before we let go of the transport.
            var info = await client.Link.Completion.WaitAsync(token);
            Assert.Equal(new LinkDisconnectInfo(LinkDisconnectReason.RemoteClose, LinkCodes.Normal), info);

            // Before, every inbound stream added 2 s and continuous dispatch another 2 s, on top of the grace.
            Assert.True(watch.Elapsed < PeerGrace + TimeSpan.FromSeconds(1.5),
                $"Closing took {watch.Elapsed.TotalSeconds:F1} s.");
        }
        finally
        {
            await client.Link.DisposeAsync();
            await server.Link.DisposeAsync();
        }
    }

    private sealed class Receiver : ICloseFirst, ICloseSecond, ICloseThird
    {
        private i32 _count;

        public i32 Count => Volatile.Read(ref _count);

        public void Hello(i32 value) => Interlocked.Increment(ref _count);
    }
}
