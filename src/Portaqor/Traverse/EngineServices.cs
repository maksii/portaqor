using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Files;
using Portaqor.Hosting;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.Vestige;

namespace Portaqor.Traverse;

/// <summary>What every attempt needs. Singleton.</summary>
internal sealed record EngineServices(
    IDatabase Database,
    WorkUnits Units,
    CallFactory Calls,
    IServiceScopeFactory Scopes,
    Registrations Registrations,
    PortaqorSettings Settings,
    StartupState Startup,
    AttemptAccess Access,
    SingleJobs Singles,
    IIncomingFiles Files,
    IAuditTrail Audit,
    EndedJobLog EndedJobs,
    IRequestJournal Journal,
    IRedactor Redactor,
    EngineTimes Times,
    TimeProvider Time,
    ILogger<JobAttempt> Logger);
