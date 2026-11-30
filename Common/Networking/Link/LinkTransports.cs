using Common.Networking.AjivaQuic;
using Common.Networking.Quic;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Common.Networking.Link;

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
}

public static class LinkServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="QFactory"/> and <see cref="LinkTransports"/> with the transports <paramref name="configure"/>
    /// adds, for example <c>services.AddLink(link => link.AddQuic().AddTcp(TcpSecurity.Plain))</c>.
    /// </summary>
    public static IServiceCollection AddLink(this IServiceCollection services, Action<LinkBuilder> configure)
    {
        services.TryAddSingleton<LinkTransports>();
        services.TryAddSingleton<QFactory>();
        configure(new LinkBuilder(services));
        return services;
    }
}
