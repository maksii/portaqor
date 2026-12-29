using Microsoft.Extensions.Logging;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.Rift;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.Tether;
using Portaqor.Threshold;
using Portaqor.Traverse;

namespace Portaqor.Calls;

/// <summary>
/// Makes calls. Singleton. It holds the small factories through which each module supplies its part of a context.
/// </summary>
internal sealed class CallFactory(
    IJobsFactory jobs,
    ILiveFactory live,
    IOutboundFactory outbound,
    IDataverseFactory dataverse,
    IAccessCacheFactory access,
    ILogSwitches logSwitches,
    WorkUnits units,
    TimeProvider time,
    ILoggerFactory loggers,
    IRedactor? redactor = null,
    Registrations? registrations = null)
{
    public IJobsFactory Jobs { get; } = jobs;

    public ILiveFactory Live { get; } = live;

    public IOutboundFactory Outbound { get; } = outbound;

    public IDataverseFactory Dataverse { get; } = dataverse;

    public IAccessCacheFactory Access { get; } = access;

    public ILogSwitches LogSwitches { get; } = logSwitches;

    public WorkUnits Units { get; } = units;

    public TimeProvider Time { get; } = time;

    public AuditLimits HandlerNotes { get; } = registrations?.HandlerNotes ?? AuditLimits.Default;

    public IRedactor? Redactor { get; } = redactor;

    /// <summary>What handlers write to. Dependency injection always supplies the redactor, only a test can leave it out.</summary>
    public ILogger HandlerLogger { get; } = redactor is null ? loggers.CreateLogger("Portaqor.Handler") : new RedactedLogger(loggers.CreateLogger("Portaqor.Handler"), redactor);

    public CallState Create(CallStart start) => new(this, start);
}
