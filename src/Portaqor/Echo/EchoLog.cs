using Microsoft.Extensions.Logging;

namespace Portaqor.Echo;

/// <summary>Everything that this module logs. Exceptions come as text from the redactor.</summary>
internal static partial class EchoLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "An event of the kind {Kind} with the number {Number} of {Environment}/{Site}, {Originator}, cannot be sent to pages: {Error}")]
    public static partial void BadEvent(ILogger logger, string kind, long number, string environment, string site, string originator, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "The rules of a live stream could not be checked, so its events wait: {Error}")]
    public static partial void CheckFailed(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Events cannot be read. Pages get them later: {Error}")]
    public static partial void ReadFailed(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Events are read again.")]
    public static partial void ReadsAgain(ILogger logger);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Events for pages are more than {Seconds} seconds late. When PostgreSQL works, a transaction in any database of its server is open for too long.")]
    public static partial void Delayed(ILogger logger, int seconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Events for pages are in time again.")]
    public static partial void InTime(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The history of events has changed, as after a restore or a failover. All pages read their state again.")]
    public static partial void HistoryChanged(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "A page of {Originator} on {Environment}/{Site} did not read its stream or answer, so it was disconnected.")]
    public static partial void SlowReader(ILogger logger, string environment, string site, string originator);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A page asked to follow {Count} things that it may not, {Jobs} jobs among them. Scopes: {Scopes}.")]
    public static partial void Refused(ILogger logger, int count, int jobs, string scopes);

    [LoggerMessage(Level = LogLevel.Error, Message = "The care for open streams failed once: {Error}")]
    public static partial void WatchFailed(ILogger logger, string error);
}
