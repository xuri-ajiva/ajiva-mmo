using Engine.Client.Renderer.ClientCommon;
using Engine.Common.Core;
using Engine.Common.Core.Systems;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class LayerStackTests
{
    /// <summary>It happens on the render thread, where nobody waits for it: the window would stay, dead.</summary>
    [Fact]
    public async Task A_layer_that_fails_to_attach_ends_the_application()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var exitCode = Environment.ExitCode;
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection([new("PeriodicUpdater:Render", "00:00:00.001")]);
        builder.Services.AddLogging();
        builder.Services.AddMetrics();
        builder.Services.AddSingleton(new Instrumentation("Test", "1.0.0"));
        builder.Services.AddService<PeriodicUpdater>();
        builder.Services.AddService<LayerStack>();
        using var host = builder.Build();
        var (first, failing, last) = (new Layer(), new Layer { Fails = true }, new Layer());
        var stack = host.Services.GetRequiredService<LayerStack>();
        stack.PushLayer(first);
        stack.PushLayer(failing);
        stack.PushLayer(last);
        try
        {
            await host.StartAsync(cancellation);
            await host.WaitForShutdownAsync(cancellation).WaitAsync(TimeSpan.FromSeconds(10), cancellation);
            Assert.Equal(1, Environment.ExitCode);
        }
        finally
        {
            Environment.ExitCode = exitCode;
        }

        Assert.False(last.Attached);
        Assert.Equal((true, false, false), (first.Detached, failing.Detached, last.Detached));
    }

    private sealed class Layer : IAjivaLayer
    {
        private bool _enabled = true;
        public bool Fails { get; init; }
        public bool Attached { get; private set; }
        public bool Detached { get; private set; }
        public ref bool Enabled => ref _enabled;
        public void Attach() => Attached = !Fails ? true : throw new InvalidOperationException("It fails.");
        public void Detach() => Detached = true;

        public void Update(UpdateInfo info)
        {
        }
    }
}
