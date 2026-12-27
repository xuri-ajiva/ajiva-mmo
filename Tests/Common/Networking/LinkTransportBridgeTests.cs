using System.IO.Pipelines;
using System.Net;
using System.Net.Quic;
using System.Net.WebSockets;
using System.Threading.Channels;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Link.Mux;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Networking.Transport.Quic;
using Engine.Common.Core.Networking.Transport.WebSocket;
using Engine.Common.Core.Rpc;
using Xunit;

namespace Tests.Common.Networking;

public sealed class LinkTransportBridgeTests
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    [Fact(Timeout = 10_000)]
    public async Task WebSocket_mux_connection_runs_full_rpc_round_trip()
    {
        var token = TestContext.Current.CancellationToken;
        var (clientTransport, serverTransport) = CreateWebSocketPair();

        var replies = Channel.CreateUnbounded<i64>();
        var (client, server, access) = CreateLatencyPeers(replies.Writer);
        await using var clientLink = client.Link;
        await using var serverLink = server.Link;

        await Task.WhenAll(
            clientLink.InitClientAsync(clientTransport, accessToken: null, token),
            serverLink.InitServerAsync(serverTransport, access, token)).WaitAsync(token);
        serverLink.PollContinuously(server);
        clientLink.PollContinuously(client);

        var proxy = client.GetProxy<ILatency>();
        i64[] samples = [1, 42, -99, i64.MaxValue];
        foreach (var sample in samples)
            proxy.Ping(sample);

        foreach (var expected in samples)
            Assert.Equal(expected, await replies.Reader.ReadAsync(token));

        await serverLink.CloseAsync(LinkCodes.Kicked).WaitAsync(token);
        var disconnect = await clientLink.Completion.WaitAsync(token);
        Assert.Equal(LinkDisconnectReason.RemoteClose, disconnect.Reason);
        Assert.Equal(LinkCodes.Kicked, disconnect.ErrorCode);
    }

    [Fact(Timeout = 10_000)]
    public async Task Bridge_forwards_rpc_and_close_codes_between_websocket_and_quic()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
            return;

        var token = TestContext.Current.CancellationToken;

        var quic = new QuicTransport();
        await using var listener = await quic.ListenAsync(new IPEndPoint(IPAddress.Loopback, 0), token);
        var (wsClient, wsFrontend) = CreateWebSocketPair();

        var backendConnect = quic.ConnectAsync(LinkAddress.From(QuicTransport.SchemeName, listener.LocalEndPoint), token).AsTask();
        var serverAccept = listener.AcceptAsync(token).AsTask();
        var quicBackend = await backendConnect;
        var quicServer = await serverAccept;

        var bridgeTask = LinkTransportBridge.RunAsync(wsFrontend, quicBackend, logger: null, token);

        var replies = Channel.CreateUnbounded<i64>();
        var (client, server, access) = CreateLatencyPeers(replies.Writer);
        await using var clientLink = client.Link;
        await using var serverLink = server.Link;

        await Task.WhenAll(
            clientLink.InitClientAsync(wsClient, accessToken: null, token),
            serverLink.InitServerAsync(quicServer, access, token)).WaitAsync(token);
        serverLink.PollContinuously(server);
        clientLink.PollContinuously(client);

        var proxy = client.GetProxy<ILatency>();
        for (i64 i = 1; i <= 10; i++)
            proxy.Ping(i * 100);

        for (i64 i = 1; i <= 10; i++)
            Assert.Equal(i * 100, await replies.Reader.ReadAsync(token));

        await serverLink.CloseAsync(LinkCodes.Kicked).WaitAsync(token);
        var disconnect = await clientLink.Completion.WaitAsync(token);
        Assert.Equal(LinkDisconnectReason.RemoteClose, disconnect.Reason);
        Assert.Equal(LinkCodes.Kicked, disconnect.ErrorCode);

        await bridgeTask.WaitAsync(token);
    }

    [Fact(Timeout = 10_000)]
    public async Task Bridge_forwards_large_asset_closure_over_websocket_and_quic()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
            return;

        var token = TestContext.Current.CancellationToken;

        var quic = new QuicTransport();
        await using var listener = await quic.ListenAsync(new IPEndPoint(IPAddress.Loopback, 0), token);
        var (wsClient, wsFrontend) = CreateWebSocketPair();

        var backendConnect = quic.ConnectAsync(LinkAddress.From(QuicTransport.SchemeName, listener.LocalEndPoint), token).AsTask();
        var serverAccept = listener.AcceptAsync(token).AsTask();
        var quicBackend = await backendConnect;
        var quicServer = await serverAccept;

        var bridgeTask = LinkTransportBridge.RunAsync(wsFrontend, quicBackend, logger: null, token);

        var received = new TaskCompletionSource<AssetClosure>(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = RpcSystemDescriptors.Get<IAssetCatalog>();
        var catalogClient = RpcSystemDescriptors.Get<IAssetCatalogClient>();
        var entries = new List<AssetEntry>(300);
        for (var i = 0; i < 300; i++)
        {
            var id = AssetId.FromKey($"asset/{i}");
            var deps = i > 0 ? new[] { new AssetDependency(entries[i - 1].Id, AssetChannels.Render) } : Array.Empty<AssetDependency>();
            var blobs = new[] { new AssetBlob(AssetChannels.Render, (u64)i, BlobHash.Compute([(u8)i, (u8)(i >> 8)]), (u64)(1024 + i)) };
            entries.Add(new AssetEntry(id, AssetType.Mesh, $"sponza/mesh/long_name_mesh_{i:D4}", blobs, deps));
        }

        var expectedClosure = new AssetClosure(42, entries[^1].Id, AssetChannels.Render, entries);

        var server = new LinkTestPeer([new(catalogClient)], []);
        var client = new LinkTestPeer([new(catalog)], [new(catalogClient, new TestCatalogClient(received))]);
        var served = new LinkServedSystems();
        served.AddPerConnection(catalog, LinkRole.Public, gated: false, ctx => new TestCatalogServer(ctx, expectedClosure));
        var called = new LinkCalledSystems();
        called.Add(catalogClient.SystemId, LinkRole.Public);
        var access = new LinkServerAccess(served, called, LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator());

        await using var clientLink = client.Link;
        await using var serverLink = server.Link;

        await Task.WhenAll(
            clientLink.InitClientAsync(wsClient, accessToken: null, token),
            serverLink.InitServerAsync(quicServer, access, token)).WaitAsync(token);
        serverLink.PollContinuously(server);
        clientLink.PollContinuously(client);

        client.GetProxy<IAssetCatalog>().ResolveClosure(7, expectedClosure.Root, 0, AssetChannels.Render);

        var actual = await received.Task.WaitAsync(token);
        Assert.Equal(expectedClosure.Revision, actual.Revision);
        Assert.Equal(expectedClosure.Assets.Count, actual.Assets.Count);
        Assert.True(expectedClosure.HasSameContent(actual));

        await serverLink.CloseAsync(LinkCodes.Normal).WaitAsync(token);
        await clientLink.Completion.WaitAsync(token);
        await bridgeTask.WaitAsync(token);
    }

    private sealed class TestCatalogServer(IRpcContext peer, AssetClosure closure) : IAssetCatalog
    {
        public void ResolveClosure(u32 requestId, AssetId root, u64 revision, AssetChannels channels) =>
            peer.GetProxy<IAssetCatalogClient>().Closure(requestId, closure);
        public void ListAssets(u32 requestId, u64 revision, AssetType type) { }
        public void FollowRevisions(bool follow) { }
    }

    private sealed class TestCatalogClient(TaskCompletionSource<AssetClosure> received) : IAssetCatalogClient
    {
        public void Closure(u32 requestId, AssetClosure closure) => received.TrySetResult(closure);
        public void Assets(u32 requestId, u64 revision, AssetSummary[] entries) { }
        public void Failed(u32 requestId, string reason) => received.TrySetException(new Exception(reason));
        public void RevisionPublished(u64 revision, ReadOnlySpan<AssetId> changed) { }
        public void Offer(ReadOnlySpan<BlobHash> blobs) { }
    }

    private static (LinkMuxConnection Client, LinkMuxConnection Server) CreateWebSocketPair()
    {
        var c2s = new Pipe();
        var s2c = new Pipe();
        var clientWs = WebSocket.CreateFromStream(
            new PipeDuplexStream(s2c.Reader, c2s.Writer),
            new WebSocketCreationOptions { IsServer = false, KeepAliveInterval = Timeout.InfiniteTimeSpan });
        var serverWs = WebSocket.CreateFromStream(
            new PipeDuplexStream(c2s.Reader, s2c.Writer),
            new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = Timeout.InfiniteTimeSpan });

        return (
            new LinkMuxConnection(new WebSocketDuplexStream(clientWs), isClient: true, IdleTimeout),
            WebSocketTransport.Accept(serverWs, idleTimeout: IdleTimeout));
    }

    private static (LinkTestPeer Client, LinkTestPeer Server, LinkServerAccess Access) CreateLatencyPeers(
        ChannelWriter<i64> replies)
    {
        var ping = RpcSystemDescriptors.Get<ILatency>();
        var pong = RpcSystemDescriptors.Get<ILatencyClient>();
        var server = new LinkTestPeer([new(pong)], []);
        var client = new LinkTestPeer([new(ping)], [new(pong, new PongReceiver(replies))]);
        var served = new LinkServedSystems();
        served.AddPerConnection(ping, LinkRole.Public, gated: false, context => new PingResponder(context));
        var called = new LinkCalledSystems();
        called.Add(pong.SystemId, LinkRole.Public);
        var access = new LinkServerAccess(served, called, LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator());
        return (client, server, access);
    }

    private sealed class PingResponder(IRpcContext peer) : ILatency
    {
        public void Ping(i64 clientTimestamp) => peer.GetProxy<ILatencyClient>().Pong(clientTimestamp);
    }

    private sealed class PongReceiver(ChannelWriter<i64> replies) : ILatencyClient
    {
        public void Pong(i64 clientTimestamp) => replies.TryWrite(clientTimestamp);
    }

    private sealed class PipeDuplexStream(PipeReader input, PipeWriter output) : Stream
    {
        private readonly Stream _read = input.AsStream();
        private readonly Stream _write = output.AsStream();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override i64 Length => throw new NotSupportedException();
        public override i64 Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<i32> ReadAsync(Memory<u8> buffer, CancellationToken cancellationToken = default)
            => _read.ReadAsync(buffer, cancellationToken);
        public override Task<i32> ReadAsync(u8[] buffer, i32 offset, i32 count, CancellationToken cancellationToken)
            => _read.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<u8> buffer, CancellationToken cancellationToken = default)
            => _write.WriteAsync(buffer, cancellationToken);
        public override Task WriteAsync(u8[] buffer, i32 offset, i32 count, CancellationToken cancellationToken)
            => _write.WriteAsync(buffer, offset, count, cancellationToken);
        public override void Flush() => _write.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _write.FlushAsync(cancellationToken);
        public override i32 Read(u8[] buffer, i32 offset, i32 count) => _read.Read(buffer, offset, count);
        public override void Write(u8[] buffer, i32 offset, i32 count) => _write.Write(buffer, offset, count);
        public override i64 Seek(i64 offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(i64 value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _read.Dispose();
                _write.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _read.DisposeAsync();
            await _write.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
