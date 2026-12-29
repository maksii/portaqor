using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Storage;

namespace Portaqor.Scry;

/// <summary>
/// Keeps denied and failed calls for staff, and writes one log entry, the metrics and the span data for every call. Singleton, safe for
/// concurrent use.
/// </summary>
internal interface IRequestJournal
{
    /// <summary>
    /// A call or an attempt of a job ended. A denial or failure of a request is also stored, with <see cref="CallState.About"/>, in the
    /// background from a bounded queue: this never waits and never throws, and with a full queue the oldest entry is dropped and counted.
    /// </summary>
    /// <remarks>
    /// <c>status</c>: HTTP status. Null for an attempt of a job, whose end is stored with the job.<br/>
    /// <c>code</c>: Error code, or how an attempt ended, from <see cref="Vestige.AuditOutcome"/>.<br/>
    /// <c>error</c>: Goes to the log after redaction, never to the page.
    /// </remarks>
    void Completed(CallState call, int? status, string? code, Exception? error);

    /// <summary>
    /// The repeated check of an open stream refused something or could not be answered. Stored like the refusal of a call, at most once a minute for
    /// each receiver, and during an outage only for some of them.
    /// </summary>
    void StreamLost(CallState call, ErrorCode code, RowReference? record, string reason);

    /// <summary>
    /// A call was refused before it was known who asks: only counted by hour, and logged with the reference. Stored rows would let
    /// strangers fill the table.
    /// </summary>
    /// <remarks><c>caller</c>: A registered calling system, so staff can tell them apart. It is counted with the reason.</remarks>
    void Refused(SiteRuntime? site, string reference, RefusalReason reason, string? detail, IPAddress? address, string? caller = null);
}

internal enum RefusalReason
{
    UnknownSite,
    ClientHeader,
    Origin,

    /// <summary>With the <see cref="Sigil.TokenFailure"/> as detail.</summary>
    Token,
    Size,
    ContentType,
    QueryString,
    Limit,
    Caller,

    /// <summary>A checked caller sent an event that cannot be taken.</summary>
    Content,

    /// <summary>A caller got 503, so its event was not taken now.</summary>
    Unavailable,

    /// <summary>The environment was not checked since the start, because Dataverse or PostgreSQL did not answer yet.</summary>
    NotReady,

    /// <summary>
    /// A body in the name of a caller with a signature was given up, because others needed its room. Nothing had proven who sent it.
    /// </summary>
    NoRoom,
}

/// <summary>Removes secrets from texts. Singleton, safe for concurrent use.</summary>
internal interface IRedactor
{
    /// <summary>
    /// Replaces every configured secret, everything that looks like a token, key or password, and U+0000, and cuts the text. For every
    /// text that is logged or stored and does not come from Portaqor's own code.
    /// </summary>
    string Redact(string text);

    /// <summary>Type, redacted message and stack of an exception and its causes.</summary>
    string Describe(Exception exception);
}

/// <summary>Detailed logging that staff switched on for a time. Singleton, safe for concurrent use.</summary>
internal interface ILogSwitches
{
    /// <summary>
    /// From memory. True when the contact, the operation or the job of the call has detailed logging now. Asked through
    /// <see cref="CallState.IsDetailed"/>.
    /// </summary>
    bool IsDetailed(CallState call);

    /// <summary>
    /// Switches detailed logging on and tells every instance after the commit. More than 24 hours throws <see cref="ErrorCode.Invalid"/>.
    /// The caller writes the audit in the same unit of work.
    /// </summary>
    void Add(UnitOfWork work, LogSwitch entry);

    /// <summary>Ends it early. Nothing happens when it is over.</summary>
    void End(UnitOfWork work, Guid id);
}

/// <summary>Detailed logging for one contact, operation or job.</summary>
/// <remarks>
/// <c>Value</c>: ID of the contact, name of the operation, or type or ID of the job.<br/>
/// <c>Environment</c>: Null for all.<br/>
/// <c>By</c>: <c>staff:{object ID}</c> or <c>command</c>.
/// </remarks>
internal sealed record LogSwitch(Guid Id, LogSwitchKind Kind, string Value, EnvironmentRuntime? Environment, string By, TimeSpan Duration);

internal enum LogSwitchKind
{
    Contact,
    Operation,
    Job,
}

/// <summary>Names for OpenTelemetry. The host decides where the data goes.</summary>
internal static class Telemetry
{
    public const string Name = "Portaqor";

    public static ActivitySource Source { get; } = new(Name, ProductVersion.Text);

    public static Meter Meter { get; } = new(Name, ProductVersion.Text);

    /// <summary>For every histogram in seconds. The buckets that OpenTelemetry takes without advice are made for milliseconds.</summary>
    public static InstrumentAdvice<double> Seconds { get; } = new() { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 300] };
}
