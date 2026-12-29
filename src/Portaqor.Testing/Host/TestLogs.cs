using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Portaqor.Testing;

/// <summary>Keeps what the host logs.</summary>
internal sealed class TestLogs(int limit) : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(Lines, categoryName, limit);

    public void Dispose() { }

    private sealed class Logger(ConcurrentQueue<string> lines, string category, int limit) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => limit > 0 && logLevel is not LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var line = $"{logLevel} {category}: {formatter(state, exception)}{(exception is null ? "" : $"\n{exception}")}";
            if (limit == int.MaxValue) lines.Enqueue(line);
            else lock (lines)
            {
                if (lines.Count == limit) lines.TryDequeue(out _);
                lines.Enqueue(line);
            }
        }
    }
}
