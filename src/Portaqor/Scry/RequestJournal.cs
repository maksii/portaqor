using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Storage;
using Portaqor.Vestige;

namespace Portaqor.Scry;

/// <summary>Optional local totals for staff. No identifiers, operation names or payloads.</summary>
internal interface IRequestActivity
{
    void Record(SiteRuntime site, int? status, CallParts parts);
}

/// <inheritdoc cref="IRequestJournal"/>
internal sealed partial class RequestJournal(
    JournalQueue queue, IRedactor redactor, TimeProvider time, ILogger<RequestJournal> logger, PortaqorSettings settings, IRequestActivity? activity = null) : IRequestJournal
{
    private const int LongestReason = 500;

    /// <summary>The page went away. Nobody was denied anything, and nothing failed.</summary>
    private const int ClientClosed = 499;

    /// <summary>In a line, for what a call does not have: a job attempt has no status, and an operation no job.</summary>
    private const string Nothing = "-";

    private readonly OncePerMinute _limited = new(time);
    private readonly OncePerMinute _ended = new(time);

    // An outage holds the streams of everybody. A sample is enough to find the reason, and the rest would push out other problems.
    private readonly OncePerMinute _held = new(time, 100);

    public void Completed(CallState call, int? status, string? code, Exception? error)
    {
        try
        {
            var parts = CallParts.Of(call);
            var outcome = code ?? (status is ClientClosed ? "client_closed" : AuditOutcome.Succeeded);
            Measure(call, parts, status, outcome);
            if (!call.IsEventStream) activity?.Record(call.Site, status, parts);
            Log(call, parts, status, outcome, error);
            if (status is not >= 400 || code is null) return;
            // One page that calls too fast must not push out everything else.
            if (code == ErrorCodes.Text(ErrorCode.Limited) && !_limited.IsFirst($"{OriginatorText.Of(call)} {call.Name}")) return;
            foreach (var entry in call.LogScope.Release()) queue.Add(entry);
            queue.Add(Problem(call, parts, (short)status, code, error));
        }
        catch (Exception exception)
        {
            // The answer of the call must not depend on this.
            if (!logger.IsEnabled(LogLevel.Error)) return;
            // The call may be what is broken, and this line must still be written.
            var originator = call.Start.Originator is { } by ? OriginatorText.Of(by, call.Start.VisitorKeyHash) : "unknown";
            LogBroken(logger, call.Reference, call.Site.Environment.Name, call.Site.Name, originator, settings.Diagnostics.OmitReasons ? Nothing : redactor.Describe(exception));
        }
    }

    public void StreamLost(CallState call, ErrorCode code, RowReference? record, string reason)
    {
        try
        {
            var isRefused = code is ErrorCode.Denied;
            // Each lost scope or job is told. Staff look for the record, and several can have the same reason.
            var who = $"{call.Site.Environment.Name}/{call.Site.Name} {OriginatorText.Of(call)}";
            if (!(isRefused ? _ended.IsFirst($"{who} {record} {reason}") : _held.IsFirst(who))) return;
            foreach (var entry in call.LogScope.Release()) queue.Add(entry);
            queue.Add(Problem(call, CallParts.Of(call), (short)(isRefused ? 403 : 503), ErrorCodes.Text(code), null) with { Record = record, Reason = settings.Diagnostics.OmitReasons ? null : Line(reason) });
        }
        catch (Exception exception)
        {
            // The streams must not depend on this.
            LogBroken(logger, call.Reference, call.Site.Environment.Name, call.Site.Name, OriginatorText.Of(call), settings.Diagnostics.OmitReasons ? Nothing : redactor.Describe(exception));
        }
    }

    public void Refused(SiteRuntime? site, string reference, RefusalReason reason, string? detail, IPAddress? address, string? caller = null)
    {
        var (environment, name) = site is null ? ("-", "-") : (site.Environment.Name, site.Name);
        var text = reason.ToString();
        queue.AddRefusals(environment, name, caller is null ? text : $"{text} ({caller})", 1);
        var tags = new TagList { { "environment", environment }, { "site", name }, { "reason", text } };
        if (caller is not null) tags.Add("caller", caller);
        ScryMetrics.Refused.Add(1, tags);
        if (!logger.IsEnabled(LogLevel.Information)) return;
        var (line, network) = (detail is null || settings.Diagnostics.OmitReasons ? Nothing : Line(detail), Network(address, settings.Diagnostics.OmitNetwork) ?? Nothing);
        // Before sign-in nobody is known. A caller of the server side is known by its address.
        if (caller is null) LogRefused(logger, reference, environment, name, "unknown", text, line, network);
        else
        {
            var originator = OriginatorText.Of(new Originator(OriginatorKind.System, Name: caller));
            LogRefusedCaller(logger, caller, reference, environment, name, originator, text, line, network);
        }
    }

    private static void Measure(CallState call, CallParts parts, int? status, string outcome)
    {
        var (environment, site) = (call.Site.Environment.Name, call.Site.Name);
        // The name of a request without a registration comes from its address.
        var work = call.Definition is null && call.Kind is CallKind.Operation ? "unknown" : call.Name;
        // How long a page stays open says nothing about the service.
        if (!call.IsEventStream || status is >= 400)
        {
            if (ScryMetrics.Duration.Enabled)
                ScryMetrics.Duration.Record(parts.Total.TotalSeconds, new TagList { { "environment", environment }, { "site", site }, { "work", work }, { "outcome", outcome } });
            if (ScryMetrics.Time.Enabled)
            {
                foreach (var (part, spent) in parts.All)
                {
                    if (spent > TimeSpan.Zero)
                        ScryMetrics.Time.Add(spent.TotalSeconds, new TagList { { "environment", environment }, { "site", site }, { "work", work }, { "part", part } });
                }
            }
        }

        // The span of the request or of the attempt. It never gets the contact.
        if (Activity.Current is not { IsAllDataRequested: true } span) return;
        span.SetTag("portaqor.reference", call.Reference).SetTag("portaqor.environment", environment).SetTag("portaqor.site", site)
            .SetTag("portaqor.work", work).SetTag("portaqor.outcome", outcome);
        foreach (var (part, spent) in parts.All) span.SetTag("portaqor.time." + part, Math.Round(spent.TotalMilliseconds, 3));
        if (status is >= 500 || outcome is AuditOutcome.Failed) span.SetStatus(ActivityStatusCode.Error);
    }

    /// <summary>Enough to see where many refused calls come from, and not the address of one person.</summary>
    internal static string? Network(IPAddress? address, bool omit = false)
    {
        if (omit || address is null) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var length = address.AddressFamily is AddressFamily.InterNetwork ? 24 : 48;
        var bytes = address.GetAddressBytes();
        bytes.AsSpan(length / 8).Clear();
        return $"{new IPAddress(bytes)}/{length}";
    }

    private static LogLevel Level(CallState call, int? status, string outcome)
    {
        // A body that the sender did not deliver is no fault of the service, and anybody can cause it.
        return call.IsBodyUnsent ? (call.IsPublic ? LogLevel.Information : LogLevel.Warning)
            : status is >= 500 || outcome is AuditOutcome.Failed ? LogLevel.Error
            : (status is >= 400 and not ClientClosed) || outcome is AuditOutcome.AttemptFailed or AuditOutcome.Denied ? LogLevel.Warning
            : LogLevel.Information;
    }

    private void Log(CallState call, CallParts parts, int? status, string outcome, Exception? error)
    {
        var level = Level(call, status, outcome);
        if (!logger.IsEnabled(level)) return;
        var (environment, site, originator, work, job, rule) = (call.Site.Environment.Name, call.Site.Name, OriginatorText.Of(call), Line(call.Name), call.Lease?.JobId, call.Authorization.Rule);
        var (kind, reason) = (error?.GetType().Name, settings.Diagnostics.OmitReasons ? null : Reason(call, error));
        // What Portaqor refuses itself needs no stack.
        var exception = settings.Diagnostics.OmitReasons || call.IsBodyUnsent || error is null or PortaqorException { Code: not ErrorCode.Failed } ? null : new RedactedException(reason!, redactor.Describe(error));
        long total = (long)parts.Total.TotalMilliseconds, authorization = (long)parts.Authorization.TotalMilliseconds, dataverse = (long)parts.Dataverse.TotalMilliseconds,
            service = (long)parts.Service.TotalMilliseconds, database = (long)parts.Database.TotalMilliseconds, code = (long)parts.Code.TotalMilliseconds;
        // A value that is there stays what it is for a log store.
        IFormattable shownJob = job is { } id ? id : Absent.Value, shownStatus = status is { } number ? number : Absent.Value;
        LogCompleted(
            logger, level, exception, call.Reference, environment, site, originator, work, shownJob, shownStatus, outcome, kind ?? "", reason ?? "", rule ?? Nothing,
            total, authorization, dataverse, service, database, code);
    }

    /// <summary>One line. Portaqor writes its own errors for logs. Those of others can contain anything, so their text needs detailed logging.</summary>
    private string? Reason(CallState call, Exception? error) => error switch
    {
        null => null,
        PostgresException postgres => Line($"{nameof(PostgresException)} {DatabaseErrors.Describe(postgres)}"),
        _ when error is PortaqorException or PermanentJobException || call.IsDetailed => Line(Redactor.ExceptionMessage(error)),
        _ => error.GetType().Name,
    };

    private string Line(string text)
    {
        text = redactor.Redact(text).ReplaceLineEndings("\\n");
        return text.Length > LongestReason ? text[..LongestReason] : text;
    }

    private RequestProblem Problem(CallState call, CallParts parts, short status, string code, Exception? error) => new()
    {
        Id = Guid.CreateVersion7(),
        At = time.GetTimestamp(),
        Environment = call.Site.Environment.Name,
        Site = call.Site.Name,
        Operation = Line(call.Name),
        OriginatorKind = call.Originator.Kind.ToString().ToLowerInvariant(),
        ContactId = call.Originator.ContactId,
        OriginatorName = call.Originator.Name,
        Code = code,
        Status = status,
        Rule = call.Authorization.Rule,
        // For staff, who search by the reference that somebody tells them. The log has the names of the fields only.
        Reason = settings.Diagnostics.OmitReasons ? null : error is PortaqorException { Fields: not null } refused ? Line(EnteredValues.Explain(refused, call.Entered)) : Reason(call, error),
        Record = call.About,
        DurationMs = (int)Math.Min(parts.Total.TotalMilliseconds, int.MaxValue),
        Timing = JsonSerializer.Serialize(parts.All.ToDictionary(part => part.Name, part => Math.Round(part.Spent.TotalMilliseconds, 1))),
        Reference = call.Reference,
        TraceId = Activity.Current?.TraceId.ToHexString(),
    };

    [LoggerMessage(Message = "{Work} ended: {Outcome} {Status} after {DurationMs} ms (authorization {AuthorizationMs}, Dataverse {DataverseMs}, services {ServiceMs}, database {DatabaseMs}, "
        + "code {CodeMs}). Rule {Rule}. Reference {Reference}, {Environment}/{Site}, {Originator}, job {JobId}. {ErrorKind} {Reason}")]
    private static partial void LogCompleted(
        ILogger logger, LogLevel level, Exception? exception, string reference, string environment, string site, string originator, string work, IFormattable jobId, IFormattable status, string outcome,
        string errorKind, string reason, string rule, long durationMs, long authorizationMs, long dataverseMs, long serviceMs, long databaseMs, long codeMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "A call was refused before sign-in: {Reason} {Detail}. Reference {Reference}, site {Environment}/{Site}, originator {Originator}, from {Network}.")]
    private static partial void LogRefused(ILogger logger, string reference, string environment, string site, string originator, string reason, string detail, string network);

    [LoggerMessage(Level = LogLevel.Information, Message = "A call of the caller {Caller} was refused: {Reason} {Detail}. Reference {Reference}, site {Environment}/{Site}, {Originator}, from {Network}.")]
    private static partial void LogRefusedCaller(
        ILogger logger, string caller, string reference, string environment, string site, string originator, string reason, string detail, string network);

    [LoggerMessage(Level = LogLevel.Error, Message = "The end of the call {Reference} of {Environment}/{Site}, {Originator}, could not be recorded: {Error}")]
    private static partial void LogBroken(ILogger logger, string reference, string environment, string site, string originator, string error);

    /// <summary>Stands in a line for a value that a call does not have.</summary>
    private sealed class Absent : IFormattable
    {
        public static readonly Absent Value = new();

        public string ToString(string? format, IFormatProvider? formatProvider) => Nothing;

        public override string ToString() => Nothing;
    }

    /// <summary>Remembers keys for up to a minute.</summary>
    private sealed class OncePerMinute(TimeProvider time, int most = 10_000)
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private long _since = time.GetTimestamp();

        /// <summary>False when it is full, too: then more than enough was stored in this minute.</summary>
        public bool IsFirst(string key)
        {
            lock (_seen)
            {
                if (time.GetElapsedTime(_since) > TimeSpan.FromMinutes(1))
                {
                    _seen.Clear();
                    _since = time.GetTimestamp();
                }

                return _seen.Count < most && _seen.Add(key);
            }
        }
    }
}

/// <summary>Where the time of a call went. Together they are its length, unless parts ran side by side.</summary>
/// <param name="Total">Length of the call.</param>
/// <param name="Authorization">Rules, with the questions to Dataverse and services that they need.</param>
/// <param name="Dataverse">Requests to Dataverse.</param>
/// <param name="Service">Requests to other services.</param>
/// <param name="Database">Units of work in PostgreSQL.</param>
/// <param name="Code">The rest: the handler and Portaqor itself.</param>
internal readonly record struct CallParts(TimeSpan Total, TimeSpan Authorization, TimeSpan Dataverse, TimeSpan Service, TimeSpan Database, TimeSpan Code)
{
    public (string Name, TimeSpan Spent)[] All =>
        [("authorization", Authorization), ("dataverse", Dataverse), ("service", Service), ("database", Database), ("code", Code)];

    public static CallParts Of(CallState call)
    {
        var times = call.Timings;
        var (authorization, dataverse, service, database) = (times[CallPart.Authorization], times[CallPart.Dataverse], times[CallPart.Service], times[CallPart.Database]);
        var total = times.Elapsed;
        var rest = total - authorization - dataverse - service - database;
        return new(total, authorization, dataverse, service, database, rest > TimeSpan.Zero ? rest : TimeSpan.Zero);
    }
}
