using System.Net;
using Engine.Common.Core;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Networking.Transport.Quic;
using Engine.Common.Core.Networking.Transport.WebSocket;
using Engine.Server.Core.Rpc;
using Engine.Server.WebProxy;

var builder = WebApplication.CreateBuilder(args);

var proxyOptions = builder.Configuration.GetSection("WebProxy").Get<WebProxyOptions>() ?? new WebProxyOptions();
builder.Services.AddSingleton(proxyOptions);
builder.Services.AddSingleton(new Instrumentation("WebProxy.Service", "1.0.0"));
builder.Services.AddLink(link => link.AddQuic().AddWebSocket().UseTokenKey(builder.Configuration));
builder.Services.AddClusterObservationProxy();
builder.Services.AddSingleton<ClusterTargetDirectory>();
builder.Services.AddAsRpcSystem<IClusterMapListener, ClusterTargetDirectory>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ClusterTargetDirectory>());
builder.Services.AddSingleton<IEdgeSessionHandler, PassthroughEdgeSessionHandler>();

var app = builder.Build();
app.UseWebSockets();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/api/status", (ClusterTargetDirectory directory, IEdgeSessionHandler sessions) => Results.Ok(new
{
    gateway = directory.ResolveGateway().ToString(),
    assets = directory.ResolveAssetServer().ToString(),
    observingCluster = directory.IsObserving,
    activeSessions = sessions.ActiveSessions,
    servers = directory.Servers.Select(s => new
    {
        id = s.ServerId.Value,
        name = s.Name,
        address = s.Address,
        gamePort = s.GamePort,
        ready = s.IsReady,
    }),
}));

app.Map("/ws/gateway", async (HttpContext context, ClusterTargetDirectory directory, IEdgeSessionHandler sessions) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    var upstream = directory.ResolveGateway();
    var socket = await AcceptLinkWebSocketAsync(context);
    await sessions.HandleAsync(socket, upstream, RemoteEndPoint(context), LocalEndPoint(context), context.RequestAborted);
});

app.Map("/ws/assets", async (HttpContext context, ClusterTargetDirectory directory, IEdgeSessionHandler sessions) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    var upstream = directory.ResolveAssetServer();
    var socket = await AcceptLinkWebSocketAsync(context);
    await sessions.HandleAsync(socket, upstream, RemoteEndPoint(context), LocalEndPoint(context), context.RequestAborted);
});

app.Map("/ws/server/{serverId:int}", async (i32 serverId, HttpContext context, ClusterTargetDirectory directory,
    IEdgeSessionHandler sessions) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    if (serverId is < 0 or > u16.MaxValue || !directory.TryResolveServerId((u16)serverId, out var upstream))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsync($"Ready game server {serverId} not found.");
        return;
    }

    var socket = await AcceptLinkWebSocketAsync(context);
    await sessions.HandleAsync(socket, upstream, RemoteEndPoint(context), LocalEndPoint(context), context.RequestAborted);
});

app.Map("/ws/game", async (HttpContext context, ClusterTargetDirectory directory, IEdgeSessionHandler sessions) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    var target = context.Request.Query["target"].ToString();
    if (!directory.TryResolveGameTarget(target, out var upstream, out var error))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsync(error ?? "Invalid target.");
        return;
    }

    var socket = await AcceptLinkWebSocketAsync(context);
    await sessions.HandleAsync(socket, upstream, RemoteEndPoint(context), LocalEndPoint(context), context.RequestAborted);
});

app.Run();

static Task<System.Net.WebSockets.WebSocket> AcceptLinkWebSocketAsync(HttpContext context)
{
    var subProtocol = context.WebSockets.WebSocketRequestedProtocols
        .FirstOrDefault(p => string.Equals(p, WebSocketTransport.SubProtocol, StringComparison.OrdinalIgnoreCase));
    return context.WebSockets.AcceptWebSocketAsync(subProtocol);
}

static IPEndPoint? RemoteEndPoint(HttpContext context)
    => context.Connection.RemoteIpAddress is { } ip ? new IPEndPoint(ip, context.Connection.RemotePort) : null;

static IPEndPoint? LocalEndPoint(HttpContext context)
    => context.Connection.LocalIpAddress is { } ip ? new IPEndPoint(ip, context.Connection.LocalPort) : null;
