using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Transport.Quic;
using Engine.Common.Core.Rpc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Engine.Common.Core.Networking.Link;

/// <summary>The registered transports, by scheme.</summary>
public sealed class LinkTransports
{
    public const string DefaultScheme = QuicTransport.SchemeName;

    private readonly Dictionary<string, ILinkTransport> _byScheme;

    public LinkTransports(IEnumerable<ILinkTransport> transports)
    {
        _byScheme = new Dictionary<string, ILinkTransport>(StringComparer.OrdinalIgnoreCase);
        foreach (var transport in transports)
        {
            if (!_byScheme.TryAdd(transport.Scheme, transport))
                throw new InvalidOperationException($"Two Link transports are registered for scheme '{transport.Scheme}'.");
        }
    }

    public ILinkTransport Get(string scheme)
        => _byScheme.TryGetValue(scheme, out var transport)
            ? transport
            : throw new NotSupportedException(
                $"No Link transport for scheme '{scheme}'. Registered: {string.Join(", ", _byScheme.Keys)}.");
}

/// <summary>Chooses the transports a process supports; see <see cref="LinkServiceCollectionExtensions.AddLink"/>.</summary>
public sealed class LinkBuilder(IServiceCollection services)
{
    public IServiceCollection Services { get; } = services;

    public LinkBuilder AddTransport(ILinkTransport transport)
    {
        Services.AddSingleton(transport);
        return this;
    }

    /// <summary>Signs and validates access tokens with <paramref name="secret"/>; see <see cref="LinkTokenSigner"/>.</summary>
    public LinkBuilder UseTokenKey(string secret)
    {
        var signer = LinkTokenSigner.FromSecret(secret);
        Services.AddSingleton<ILinkTokenIssuer>(signer);
        Services.AddSingleton<ILinkTokenValidator>(signer);
        return this;
    }

    /// <summary>
    /// <see cref="UseTokenKey(string)"/> with the key at <see cref="LinkTokenSigner.ConfigurationKey"/>, if there is one.
    /// Without a key the process can't mint tokens and its servers reject every token (tokenless peers still connect).
    /// </summary>
    public LinkBuilder UseTokenKey(IConfiguration configuration)
        => configuration[LinkTokenSigner.ConfigurationKey] is { Length: > 0 } secret ? UseTokenKey(secret) : this;
}

public static class LinkServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="LinkEndpointFactory"/> and <see cref="LinkTransports"/> with the transports <paramref name="configure"/>
    /// adds, for example <c>services.AddLink(link => link.AddQuic().AddTcp(TcpSecurity.Plain))</c>, plus the default
    /// access policy (<see cref="LinkAccessPolicy.TrustTokens"/>) and, unless <see cref="LinkBuilder.UseTokenKey(string)"/>
    /// is called, a validator that rejects every token. Register your own <see cref="ILinkAccessPolicy"/> or
    /// <see cref="ILinkTokenValidator"/> to replace them.
    /// </summary>
    public static IServiceCollection AddLink(this IServiceCollection services, Action<LinkBuilder> configure)
    {
        services.TryAddSingleton<LinkTransports>();
        services.TryAddSingleton<LinkEndpointFactory>();
        services.TryAddSingleton<RpcSystemRegistry>();
        services.AddMetrics();
        services.TryAddSingleton<LinkMetrics>();
        configure(new LinkBuilder(services));
        services.TryAddSingleton<ILinkTokenValidator, NoLinkTokenValidator>();
        services.TryAddSingleton<ILinkAccessPolicy>(LinkAccessPolicy.TrustTokens);
        return services;
    }
}
