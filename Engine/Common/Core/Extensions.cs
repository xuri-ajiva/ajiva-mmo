using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Transport.Quic;
using Engine.Common.Core.Networking.Transport.Tcp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;

namespace Engine.Common.Core;

// Adds common .NET Aspire services: service discovery, resilience, health checks, and OpenTelemetry.
// This project should be referenced by each service project in your solution.
// To learn more about using this project, see https://aka.ms/dotnet/aspire/service-defaults
public static class Extensions
{
   
    public static IHostApplicationBuilder AddServiceDefaults<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddServiceDiscovery();
        builder.Services.AddSerilog();
        builder.Services.AddLink(link => link.AddQuic().AddTcp(TcpSecurity.Tls).AddTcp(TcpSecurity.Plain)
            .UseTokenKey(builder.Configuration));

        builder.ConfigureOpenTelemetry();
        return builder;
    }

    public static IHostApplicationBuilder ConfigureOpenTelemetry<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        var serviceName = builder.Environment.ApplicationName + ".Service";
        var serviceVersion = "1.0.0";

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
            logging.SetResourceBuilder(ResourceBuilder.CreateDefault().AddService(
                serviceName: serviceName,
                serviceVersion: serviceVersion));
        });

        var instrumentation = new Instrumentation(serviceName, serviceVersion);
        builder.Services.AddSingleton(instrumentation);
        builder.Services.AddSingleton(_ => instrumentation.ActivitySource);
        //builder.Services.AddSingleton<Meter>(_ => instrumentation.Meter);

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource =>
                resource.AddService(serviceName: serviceName, serviceVersion: serviceVersion))
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(serviceName, "Ajiva.*")
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation();
            })
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(serviceName)
                    .AddSource(builder.Environment.ApplicationName)
                    // Uncomment the following line to enable gRPC instrumentation (requires the OpenTelemetry.Instrumentation.GrpcNetClient package)
                    //.AddGrpcClientInstrumentation()
                    .AddHttpClientInstrumentation();
            })
            .WithLogging();

        builder.AddOpenTelemetryExporters();

        return builder;
    }

    private static IHostApplicationBuilder AddOpenTelemetryExporters<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        var useOtlpExporter = !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);

        if (useOtlpExporter)
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        // Uncomment the following lines to enable the Azure Monitor exporter (requires the Azure.Monitor.OpenTelemetry.AspNetCore package)
        //if (!string.IsNullOrEmpty(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
        //{
        //    builder.Services.AddOpenTelemetry()
        //       .UseAzureMonitor();
        //}

        return builder;
    }

    /// <summary>
    /// Returns <paramref name="configuration"/> with Serilog <c>File</c> sinks stripped when running under Aspire
    /// (<c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set), avoiding redundant disk writes alongside the dashboard.
    /// </summary>
    public static IConfiguration WithoutSerilogFileSinksUnderAspire(this IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
            return configuration;

        HashSet<string> droppedPrefixes = new(StringComparer.OrdinalIgnoreCase);
        foreach (var sink in configuration.GetSection("Serilog:WriteTo").GetChildren())
        {
            if (string.Equals(sink["Name"], "File", StringComparison.OrdinalIgnoreCase))
                droppedPrefixes.Add(sink.Path);
        }

        if (droppedPrefixes.Count == 0)
            return configuration;

        Dictionary<string, string?> filtered = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in configuration.AsEnumerable())
        {
            if (value is null) continue;
            var drop = false;
            foreach (var prefix in droppedPrefixes)
            {
                if (key.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                    || (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        && key.Length > prefix.Length
                        && key[prefix.Length] == ':'))
                {
                    drop = true;
                    break;
                }
            }

            if (!drop) filtered[key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(filtered).Build();
    }
}
