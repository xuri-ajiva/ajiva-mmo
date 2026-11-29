using System.Net;
using System.Diagnostics;
using System.Net.Quic;
using System.Net.Security;
using Common.Rpc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Common.Networking.AjivaQuic;

public class QFactory(IServiceProvider provider)
{
    private const u16 DefaultServerPort = 0;
    private const string ApplicationProtocol = "ajiva-quic";
    private static readonly List<SslApplicationProtocol> ApplicationProtocols = [new(ApplicationProtocol)];


    /// <summary>
    /// How long a silent peer is tolerated before the connection is considered lost. Keep-alives are sent at a
    /// third of this, so a healthy but idle connection never times out. Raised while a debugger is attached so
    /// breakpoints don't drop connections.
    /// </summary>
    public static TimeSpan IdleTimeout { get; set; } =
        Debugger.IsAttached ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(30);

    private static TOptions DefaultQuicConnectionOptions<TOptions>()
        where TOptions : QuicConnectionOptions, new() => new()
    {
        DefaultCloseErrorCode = QCloseCodes.Normal,
        DefaultStreamErrorCode = QCloseCodes.Normal,
        IdleTimeout = IdleTimeout,
        KeepAliveInterval = IdleTimeout / 3,
        HandshakeTimeout = TimeSpan.FromSeconds(15),
        // One control stream per connection, plus one unidirectional stream per RPC system and direction.
        MaxInboundBidirectionalStreams = 4,
        MaxInboundUnidirectionalStreams = 256,
    };

    public QServer CreateServer(i32 port) => CreateServer(new IPEndPoint(IPAddress.Any, port));

    public QServer CreateServer(IPEndPoint? iPEndPoint)
    {
        return new QServer(QuickServerFactory(provider, iPEndPoint), provider,
            provider.GetRequiredService<ILogger<QServer>>());
    }

    public QClient CreateClient(IPEndPoint? endPoint = null)
    {
        return new QClient(
            provider.GetService<QuicClientConnectionOptions>() ?? MakeClientOptions(endPoint),
            provider.GetRequiredService<RpcSystemRegistry>(),
            provider.GetRequiredService<ILogger<QClient>>()
        );
    }

    private static QuicServerConnectionOptions MakeServerOptions()
    {
        var serverOptions = DefaultQuicConnectionOptions<QuicServerConnectionOptions>();
        serverOptions.ServerAuthenticationOptions = new SslServerAuthenticationOptions
        {
            ApplicationProtocols = ApplicationProtocols,
            RemoteCertificateValidationCallback = (sender, certificate, chain, sslPolicyErrors) => true,
            ServerCertificate = CertificateHelper.GenerateManualCertificate(),
            ClientCertificateRequired = false,
            AllowTlsResume = true,
            AllowRenegotiation = false,
        };
        return serverOptions;
    }

    private static QuicClientConnectionOptions MakeClientOptions(IPEndPoint? endPoint)
    {
        var clientOptions = DefaultQuicConnectionOptions<QuicClientConnectionOptions>();
        if (endPoint is not null)
            clientOptions.RemoteEndPoint = endPoint;
        clientOptions.ClientAuthenticationOptions = new SslClientAuthenticationOptions
        {
            ApplicationProtocols = ApplicationProtocols,
            RemoteCertificateValidationCallback = (sender, certificate, chain, sslPolicyErrors) => true,
            TargetHost = endPoint?.Address.ToString(),
            EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls13,
        };
        return clientOptions;
    }


    static QuicListenerOptions QuickServerFactory(IServiceProvider provider, IPEndPoint? endPoint)
    {
        var options = provider.GetService<QuicServerConnectionOptions>() ?? MakeServerOptions();
        return new QuicListenerOptions
        {
            ListenEndPoint = endPoint ?? new IPEndPoint(IPAddress.IPv6Any, DefaultServerPort),
            ListenBacklog = 100,
            ConnectionOptionsCallback = (connection, info, token) => ValueTask.FromResult(options),
            ApplicationProtocols = ApplicationProtocols
        };
    }
}