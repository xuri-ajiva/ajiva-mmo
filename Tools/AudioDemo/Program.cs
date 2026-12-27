// Plays the test sounds and prints how far the sound is ahead of the device.
//
//   dotnet run --project Tools/AudioDemo -- [--Audio:Device=<part of a name>] [--Audio:QueueMilliseconds=<n>] [--quiet] [--gc]
//
// --quiet measures the device for 5 seconds without playing anything. --gc makes garbage collections stop .NET all the
// time meanwhile, which must not cause underruns.
using System.Numerics;
using Engine.Client.Audio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

var configuration = new ConfigurationBuilder().AddCommandLine([.. args.Where(arg => arg is not ("--quiet" or "--gc"))]).Build();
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
var collecting = args.Contains("--gc") ? Task.Run(() => CollectAll(reporting.Token)) : Task.CompletedTask;
if (args.Contains("--quiet")) await Task.Delay(5000);
else await AudioTest.RunAsync(player, new AudioListener(Vector3.Zero, Vector3.UnitX), Console.WriteLine, CancellationToken.None);
reporting.Cancel();
await report;
await collecting;
return 0;

static void CollectAll(CancellationToken cancellation)
{
    // Many small objects that stay, so that every full collection takes long.
    var kept = Enumerable.Range(0, 3_000_000).Select(i => new object[] { i }).ToArray();
    var collections = 0;
    var paused = GC.GetTotalPauseDuration();
    while (!cancellation.IsCancellationRequested)
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        collections++;
    }

    Console.WriteLine($"{collections} collections, .NET stood still for " +
                      $"{(GC.GetTotalPauseDuration() - paused).TotalMilliseconds / collections:F0} ms each");
    GC.KeepAlive(kept);
}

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
