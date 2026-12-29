using Portaqor.Calls;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>
/// A family of work that the engine runs as jobs. Registered in DI: Traverse has the consumer's jobs, Rift has incoming events, catch-up
/// and outgoing webhooks. All of them get claiming, leases, retries, the timeline and the staff page in the same way.
/// </summary>
internal interface IWorkSource
{
    /// <summary>Read once at startup.</summary>
    IReadOnlyList<WorkType> Types { get; }
}

/// <summary>One type of work.</summary>
internal sealed record WorkType
{
    public required string Name { get; init; }

    public int OldestVersion { get; init; } = 1;

    public int Version { get; init; } = 1;

    public required CallKind Kind { get; init; }

    /// <summary>Sets <see cref="CallState.Definition"/>. Only for a consumer's job.</summary>
    public Definitions.JobDefinition? Definition { get; init; }

    public Definitions.OutageSchedule Outage { get; init; } = Definitions.OutageSchedule.Default;

    /// <summary>Override the trigger's default only on the first claim of work after an end.</summary>
    public int? EndAttempts { get; init; }

    /// <summary>For event work, which has no job registration.</summary>
    public FailureDisclosure FailureDisclosure { get; init; }

    /// <summary>Running at once for each site. Null: no limit of its own.</summary>
    public int? AtMostPerSite { get; init; }

    /// <summary>
    /// For one attempt. The engine stops waiting then, whatever the handler does. It counts as a failure with the code <c>time_limit</c>.
    /// </summary>
    public required TimeSpan TimeLimit { get; init; }

    /// <summary>
    /// Waiting times between attempts, before the random part of <see cref="Jitter"/>. The last one repeats. Default: 10 s, 30 s, 2 min, 10 min.
    /// </summary>
    public IReadOnlyList<TimeSpan> Delays { get; init; } = DefaultDelays;

    internal static IReadOnlyList<TimeSpan> DefaultDelays { get; } =
        [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];

    /// <summary>
    /// Random part of each waiting time: 0.2 is 20% more or less. An outgoing webhook has none, because its last attempt must come before 72 hours.
    /// </summary>
    public double Jitter { get; init; } = DefaultJitter;

    internal const double DefaultJitter = 0.2;

    /// <summary>
    /// Runs one attempt. The call has originator, sites, reference, information, event ID and run, inside its own DI scope and log
    /// scope. For a consumer's job the input is bound and access is decided before this is called.
    /// </summary>
    /// <remarks>
    /// How an exception ends the attempt: <see cref="PermanentJobException"/> and <see cref="ErrorCode.Invalid"/> fail the job,
    /// <see cref="ErrorCode.Denied"/> ends it as denied, <see cref="ErrorCode.Unavailable"/> and <see cref="CommitUnknownException"/> give it back
    /// without counting a failure, a cancellation by the engine follows the reason of the engine, and everything else counts as a failure and is
    /// repeated.
    /// </remarks>
    public required Func<WorkAttempt, CancellationToken, Task<WorkResult>> RunAsync { get; init; }
}

/// <summary>One attempt of one job.</summary>
/// <remarks>
/// <c>Version</c>: Of the stored input.<br/>
/// <c>Input</c>: As stored.<br/>
/// <c>Failures</c>: Failed attempts before this one.
/// </remarks>
internal sealed record WorkAttempt(CallState Call, int Version, ReadOnlyMemory<byte> Input, int Failures, int MaxFailures)
{
    /// <summary>The job the event was registered to start when it arrived.</summary>
    public string? EventJob { get; init; }
}

/// <summary>How an attempt ended without an exception.</summary>
internal sealed record WorkResult
{
    public static WorkResult Done { get; } = new();

    /// <summary>UTF-8 JSON from <c>OutputContract.Write</c>. Null for work whose result nobody reads.</summary>
    public byte[]? Result { get; init; }

    /// <summary>Statements that are stored together with the end of the attempt, for example the count of a webhook endpoint.</summary>
    public Action<UnitOfWork>? Finish { get; init; }

    /// <summary>
    /// The attempt failed in an expected way: it counts as a failure, <see cref="Finish"/> is stored with it, and the text is for
    /// staff.
    /// </summary>
    public string? Failure { get; init; }
}

/// <summary>
/// The members of a context that belong to the running attempt. Made by the engine for each attempt, safe for concurrent use. After
/// the lease is lost every method throws <see cref="JobLostException"/>.
/// </summary>
internal interface IJobRun
{
    JobLease Lease { get; }

    Guid JobId => Lease.JobId;

    int Attempt => Lease.Attempt;

    /// <summary>When the job was stored.</summary>
    DateTimeOffset CreatedAt { get; }

    /// <summary>Why the handler is asked to stop.</summary>
    JobStop Stop { get; }

    /// <summary>
    /// Returns the stored result when the step is complete. Otherwise it runs the code with a new unit of work
    /// (<see cref="CallState.InUnitOfWorkAsync"/>) and stores the result with it.
    /// </summary>
    Task<TValue> StepAsync<TValue>(string name, Func<StepContext, CancellationToken, Task<TValue>> run, CancellationToken cancellationToken);

    /// <summary>As <see cref="WorkContext"/> describes it. <c>confirm</c> says whether it found the work, and what.</summary>
    Task<TValue> StartOnceAsync<TValue>(
        string name, Func<StepContext, CancellationToken, Task<TValue>> start, Func<StepContext, CancellationToken, Task<(bool IsFound, TValue Value)>> confirm,
        Backoff every, TimeSpan confirmFor, CancellationToken cancellationToken);

    /// <summary>As <see cref="JobContext"/> describes it. <c>none</c> is stored as the result when the deadline has passed.</summary>
    Task<TValue> PollAsync<TValue>(
        string name, Func<CancellationToken, Task<(bool IsFound, TValue Value)>> probe, Backoff every, TimeSpan deadline, TValue none, CancellationToken cancellationToken);

    /// <summary>As <see cref="JobContext.DisallowCancelAsync"/> describes it.</summary>
    Task DisallowCancelAsync(CancellationToken cancellationToken);

    /// <summary>As <see cref="JobContext.ReleaseFileAsync"/> describes it.</summary>
    Task ReleaseFileAsync(CancellationToken cancellationToken);

    /// <summary>The ID that <see cref="WorkContext.StepId"/> describes. It belongs to the current part, as the name of a step does.</summary>
    Guid StepId(string name);

    /// <summary>
    /// Everything after this is another part of the work with step names of its own: steps are stored as <c>{key}/{name}</c>, also in
    /// <see cref="StepContext.IdempotencyKey"/>. A catch-up calls it before each page. The handler does not run while it is called.
    /// </summary>
    /// <remarks><c>key</c>: The same for the same content in every attempt, and different for other content.</remarks>
    void BeginPart(string key);

    /// <summary>Keeps the newest progress and stores at most once a second. The last value is always stored.</summary>
    Task ReportAsync(JobProgress progress, CancellationToken cancellationToken);

    /// <summary>
    /// Returns an input that is there. Otherwise it stores the wait, closes the gate of the call with a
    /// <see cref="JobSuspendedException"/> and throws it.
    /// </summary>
    /// <remarks><c>key</c>: Names the wait. Null: waits are told apart by their order.</remarks>
    Task<JobInput<TValue>> WaitForAsync<TValue>(string input, TimeSpan deadline, string? key, CancellationToken cancellationToken) where TValue : class;

    /// <summary>As <see cref="WaitForAsync"/>. Null when the deadline of this wait has passed.</summary>
    Task<JobInput<TValue>?> TryWaitForAsync<TValue>(string input, TimeSpan deadline, string? key, CancellationToken cancellationToken) where TValue : class;

    /// <summary>Returns when this delay is over. Otherwise it queues the job for later and throws as <see cref="WaitForAsync"/> does.</summary>
    Task DelayAsync(TimeSpan delay, string? key, CancellationToken cancellationToken);

    void PartlySucceeded(IReadOnlyCollection<ItemFailure> failures);
}

/// <summary>
/// Portaqor ends this attempt because the job is waiting. Let this exception pass through the handler.
/// The job will resume in another attempt. The result of a handler that catches it is ignored.
/// </summary>
public sealed class JobSuspendedException : Exception
{
    internal JobSuspendedException() : base("The job waits. Let this exception pass.") { }
}
