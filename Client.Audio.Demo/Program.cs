// Plays the test sounds and prints how far the sound is ahead of the device.
//
//   dotnet run --project Client.Audio.Demo -- [--Audio:Device=<part of a name>] [--Audio:PeriodMilliseconds=<n>] [--quiet]
//
// --quiet measures the device for 5 seconds without playing anything.
using System.Numerics;
using Client.Audio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

var configuration = new ConfigurationBuilder().AddCommandLine([.. args.Where(arg => arg != "--quiet")]).Build();
await using var services = new ServiceCollection()
    .AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddConsole())
    .AddAudioDevice(configuration)
    .BuildServiceProvider();
var player = services.GetRequiredService<AudioPlayer>();

for (var i = 0; i < 50 && player.Stats is null; i++) await Task.Delay(100);
if (player.Stats is null)
{
    Console.WriteLine("No audio device.");
    return 1;
}

using var reporting = new CancellationTokenSource();
var report = ReportAsync(player, reporting.Token);
if (args.Contains("--quiet")) await Task.Delay(5000);
else await AudioTest.RunAsync(player, new AudioListener(Vector3.Zero, Vector3.UnitX), Console.WriteLine, CancellationToken.None);
reporting.Cancel();
await report;
return 0;

static async Task ReportAsync(AudioPlayer player, CancellationToken cancellation)
{
    while (!cancellation.IsCancellationRequested)
    {
        await Task.Delay(1000, CancellationToken.None);
        if (player.Stats is not { } stats) continue;
        Console.WriteLine($"    {stats.Period.TotalMilliseconds:F1} ms at once, {stats.Latency?.TotalMilliseconds:F1} ms ahead, " +
                          $"{stats.Underruns} underruns, {stats.HeardVoices}/{stats.TrackedVoices} voices, {stats.DroppedSounds} dropped");
    }
}
