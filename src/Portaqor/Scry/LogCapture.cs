using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Portaqor.Tether;

namespace Portaqor.Scry;

/// <summary>Takes a copy of what is logged during a call, for the staff page. Entries outside a call only go to the telemetry of the host.</summary>
internal sealed class LogCapture(JournalQueue queue, TimeProvider time) : ILoggerProvider, ISupportExternalScope
{
    /// <summary>Longer than what is stored, so a secret that is cut in the middle here is cut off completely there.</summary>
    public const int LongestMessage = 2 * Redactor.LongestText;

    private readonly JournalQueue _queue = queue;
    private readonly TimeProvider _time = time;
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    /// <summary>The web server, its HTTP client and the database driver log addresses and statements, and say nothing that staff need.</summary>
    public ILogger CreateLogger(string categoryName) =>
        categoryName.StartsWith("Microsoft.", StringComparison.Ordinal) || categoryName.StartsWith("System.", StringComparison.Ordinal) || categoryName.StartsWith("Npgsql", StringComparison.Ordinal)
            ? NullLogger.Instance
            : new Logger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose() { }

    private LogScope? FindScope()
    {
        var found = new StrongBox<LogScope?>();
        _scopes.ForEachScope(static (scope, found) => found.Value = scope as LogScope ?? found.Value, found);
        return found.Value;
    }

    private sealed class Logger(LogCapture capture, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => capture._scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Information and not LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel) || DataverseClient.IsErrorText(category, eventId) || capture.FindScope() is not { } scope) return;
            var message = formatter(state, exception);
            if (message.Length > LongestMessage) message = message[..LongestMessage];
            var entry = new LogEntry(scope.Origin, capture._time.GetTimestamp(), logLevel, category, eventId.Id, message, exception);
            if (!scope.TryKeep(entry)) capture._queue.Add(entry);
        }
    }
}
