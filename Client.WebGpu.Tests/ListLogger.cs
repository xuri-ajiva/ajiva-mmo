using System.Collections.Concurrent;

namespace Client.WebGpu.Tests;

/// <summary>Captures log entries so tests can assert on what was reported.</summary>
internal sealed class ListLogger<T>(Action<LogLevel, string>? onMessage = null) : ILogger<T>
{
    public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var message = formatter(state, exception);
        Entries.Enqueue((logLevel, message, exception));
        onMessage?.Invoke(logLevel, message);
    }
}
