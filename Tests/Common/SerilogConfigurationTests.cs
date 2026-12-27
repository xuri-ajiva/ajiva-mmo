using Engine.Common.Core;
using Microsoft.Extensions.Configuration;
using Serilog;
using Xunit;

namespace Tests.Common;

public sealed class SerilogConfigurationTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ajiva-serilog-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void File_sink_is_skipped_when_otlp_endpoint_is_configured()
    {
        var logPath = Path.Combine(_folder, "aspire.log");
        var config = BuildConfig(logPath, otlpEndpoint: "http://localhost:4317");

        using (var logger = new LoggerConfiguration()
                   .ReadFrom.Configuration(config.WithoutSerilogFileSinksUnderAspire())
                   .CreateLogger())
        {
            logger.Information("Should not hit disk");
        }

        Assert.False(File.Exists(logPath));
    }

    [Fact]
    public void File_sink_is_preserved_outside_aspire()
    {
        var logPath = Path.Combine(_folder, "standalone.log");
        var config = BuildConfig(logPath, otlpEndpoint: null);

        using (var logger = new LoggerConfiguration()
                   .ReadFrom.Configuration(config.WithoutSerilogFileSinksUnderAspire())
                   .CreateLogger())
        {
            logger.Information("Should hit disk");
        }

        Assert.True(File.Exists(logPath));
        Assert.Contains("Should hit disk", File.ReadAllText(logPath));
    }

    private static IConfiguration BuildConfig(string logPath, string? otlpEndpoint)
    {
        Dictionary<string, string?> values = new()
        {
            ["Serilog:Using:0"] = "Serilog.Sinks.File",
            ["Serilog:Using:1"] = "Serilog.Sinks.Console",
            ["Serilog:WriteTo:0:Name"] = "File",
            ["Serilog:WriteTo:0:Args:path"] = logPath,
            ["Serilog:WriteTo:1:Name"] = "Console",
        };
        if (otlpEndpoint is not null)
            values["OTEL_EXPORTER_OTLP_ENDPOINT"] = otlpEndpoint;

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
