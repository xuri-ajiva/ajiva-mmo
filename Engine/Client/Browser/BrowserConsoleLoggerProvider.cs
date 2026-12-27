using System.Collections.Concurrent;

namespace Engine.Client.Browser;

/// <summary>
/// Writes log lines to the devtools console. The Microsoft console logger is unsupported on browser-wasm, and on wasm
/// <see cref="Console"/> output is routed to <c>console.log</c>/<c>console.error</c>.
/// </summary>
internal sealed class BrowserConsoleLoggerProvider(LogLevel minimumLevel) : ILoggerProvider
{
    private readonly ConcurrentDictionary<string, BrowserConsoleLogger> _loggers = new();

    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, name => new BrowserConsoleLogger(ShortName(name), minimumLevel));

    public void Dispose() { }

    private static string ShortName(string category) => category[(category.LastIndexOf('.') + 1)..];

    private sealed class BrowserConsoleLogger(string category, LogLevel minimumLevel) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= minimumLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            var line = $"[{logLevel}] {category}: {formatter(state, exception)}";
            if (exception is not null)
                line = exception + Environment.NewLine + $"{line} => {exception.GetType().Name}: {exception.Message}";
            if (logLevel >= LogLevel.Error) Console.Error.WriteLine(line);
            else Console.WriteLine(line);
        }
    }
}
