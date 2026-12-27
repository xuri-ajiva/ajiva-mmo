using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using Client.Editor.Workspace;
using Serilog.Core;
using Serilog.Events;

namespace Client.Editor.Shots;

/// <summary>
/// Lets one process do the work of many <c>shot</c> calls, so that the GPU, the shaders and what was loaded stay. A call
/// hands its arguments to it over a named pipe and prints what it logs.
/// </summary>
internal static class ShotServer
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(200);

    /// <summary>A forgotten server gives its GPU memory back after this long without a call.</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);

    /// <summary>
    /// A call finds only a server of its own build, since the build can't change while that runs, and of the same
    /// checkout, so that the shader sources are the same.
    /// </summary>
    private static string PipeName(string store)
    {
        var identity = string.Join('|', AppContext.BaseDirectory, EditorPaths.FindResourcesRoot(), Path.GetFullPath(store));
        return $"ajiva-shot-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToLowerInvariant())), 0, 8)}";
    }

    /// <summary>Has the server run a call, printing its log here.</summary>
    /// <returns>The call's exit code, or null if there is no server or it is busy.</returns>
    public static async Task<i32?> TrySendAsync(string store, string[] args)
    {
        await using var pipe = new NamedPipeClientStream(".", PipeName(store), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(ConnectTimeout, CancellationToken.None);
        }
        catch (TimeoutException)
        {
            return null;
        }

        var (reader, writer) = (new BinaryReader(pipe), new BinaryWriter(pipe));
        writer.Write(Environment.CurrentDirectory);
        writer.Write(args.Length);
        foreach (var arg in args) writer.Write(arg);
        writer.Flush();
        while (reader.ReadBoolean()) Console.Write(reader.ReadString());
        return reader.ReadInt32();
    }

    /// <summary>Runs calls one after another until one asks to stop or none came for a while.</summary>
    /// <param name="run">Runs a call and returns its exit code; null stops the server.</param>
    /// <param name="log">Everything logged to it during a call goes to the caller.</param>
    public static async Task RunAsync(string store, Func<string[], Task<i32?>> run, ShotLog log)
    {
        // The only instance: a second server for the same calls fails here.
        await using var pipe = new NamedPipeServerStream(PipeName(store), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        while (true)
        {
            using var idle = new CancellationTokenSource(IdleTimeout);
            try
            {
                await pipe.WaitForConnectionAsync(idle.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            i32? exitCode = 0;
            try
            {
                var (reader, writer) = (new BinaryReader(pipe), new BinaryWriter(pipe));
                Environment.CurrentDirectory = reader.ReadString(); // What the paths in the arguments are relative to.
                var args = new string[reader.ReadInt32()];
                for (var i = 0; i < args.Length; i++) args[i] = reader.ReadString();

                log.Caller = writer;
                exitCode = await run(args);
                log.Caller = null;

                writer.Write(false);
                writer.Write(exitCode ?? 0);
                writer.Flush();
                await pipe.ReadAtLeastAsync(new u8[1], 1, throwOnEndOfStream: false); // Until the caller has read everything and closes its end.
            }
            catch (IOException)
            {
                // The caller was stopped.
            }
            finally
            {
                log.Caller = null;
            }

            if (exitCode is null) return;
            pipe.Disconnect();
        }
    }
}

/// <summary>Repeats the log to whoever made the current call.</summary>
internal sealed class ShotLog : ILogEventSink
{
    private readonly Lock _lock = new();

    public BinaryWriter? Caller
    {
        get;
        set
        {
            lock (_lock) field = value;
        }
    }

    public void Emit(LogEvent logEvent)
    {
        lock (_lock)
        {
            if (Caller is not { } caller) return;
            var exception = logEvent.Exception is { } e ? $"{e}{Environment.NewLine}" : "";
            try
            {
                caller.Write(true);
                caller.Write($"[{logEvent.Timestamp:HH:mm:ss} {Short(logEvent.Level)}] {logEvent.RenderMessage()}{Environment.NewLine}{exception}");
            }
            catch (IOException)
            {
                Caller = null; // It was stopped; the call runs to its end.
            }
        }

        static string Short(LogEventLevel level) => level switch
        {
            LogEventLevel.Information => "INF",
            LogEventLevel.Warning => "WRN",
            LogEventLevel.Error => "ERR",
            LogEventLevel.Fatal => "FTL",
            _ => "DBG",
        };
    }
}
