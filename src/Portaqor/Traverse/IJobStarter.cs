using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>Stores new jobs. Singleton, safe for concurrent use.</summary>
internal interface IJobStarter
{
    /// <summary>
    /// Adds a job to a unit of work and rings after the commit. The job exists exactly when the unit of work is stored. Nothing is
    /// checked here: whoever calls it has evaluated the start rule and validated the input.
    /// </summary>
    void Add(UnitOfWork work, JobStart start);

    /// <summary>
    /// Throws <see cref="ErrorCode.Limited"/> when the originator has too many unfinished jobs. For a job that a handler starts,
    /// before it changes anything in Dataverse. A job that a page starts uses <see cref="JobStart.CheckLimit"/> instead, which is exact.
    /// </summary>
    Task CheckLimitAsync(CallState call, CancellationToken cancellationToken);
}

/// <summary>A job to store.</summary>
internal sealed record JobStart
{
    /// <summary>Made by the caller with <see cref="Guid.CreateVersion7()"/>, so it is known before the commit.</summary>
    public required Guid Id { get; init; }

    /// <summary>A consumer's job or one of <see cref="Definitions.WorkNames"/>.</summary>
    public required string Type { get; init; }

    public required int Version { get; init; }

    public required int MaxFailures { get; init; }

    /// <summary>In the order that the work sees. The job belongs to the first.</summary>
    public required IReadOnlyList<SiteRuntime> Sites { get; init; }

    public required Originator Originator { get; init; }

    /// <summary>Hash of the key with which a visitor can follow the job.</summary>
    public byte[]? VisitorKeyHash { get; init; }

    /// <summary>A signed-in contact can also use a public job. Only visitors have a key.</summary>
    public bool? PublicStart { get; init; }

    public required string Reference { get; init; }

    public string? TraceId { get; init; }

    /// <summary>UTF-8 JSON from <c>InputContract.Write</c>.</summary>
    public required byte[] Input { get; init; }

    /// <summary>The row the job is about. Each attempt compares it with the input.</summary>
    public RowReference? Record { get; init; }

    public Guid? FileId { get; init; }

    public string? EventId { get; init; }

    /// <summary>The destination of a declarative job trigger at receipt, absent for ordinary handlers.</summary>
    public string? EventJob { get; init; }

    /// <summary>
    /// Key of a row of <c>incoming_event</c> that the same unit of work adds before. The job is then stored only when that row names
    /// this job, so a repeated event starts nothing.
    /// </summary>
    public byte[]? EventKeyHash { get; init; }

    public IReadOnlyDictionary<string, string> Information { get; init; } = new Dictionary<string, string>();

    public TimeSpan Delay { get; init; }

    /// <summary>
    /// From <see cref="Definitions.JobDefinition.SingleKeyOf"/>. While another job with it is unfinished the commit throws a conflict that
    /// <see cref="DatabaseErrors.IsSecondJob"/> recognizes.
    /// </summary>
    public byte[]? SingleKey { get; init; }

    /// <summary>The job has <c>OneAtATime</c>, so <see cref="SingleKey"/> is decided, also when it is null.</summary>
    public bool IsSingleChecked { get; init; }

    /// <summary>For <c>ShownOn</c>. Null for the work of Portaqor itself.</summary>
    public Definitions.JobDefinition? Job { get; init; }

    /// <summary>From <see cref="Definitions.CallDefinition.LockOf"/>.</summary>
    public Definitions.WorkLock? Lock { get; init; }

    /// <summary>The job has <c>Exclusive</c>, so <see cref="Lock"/> is decided, also when it is null.</summary>
    public bool IsLockChecked { get; init; }

    /// <summary>
    /// The job is stored only with its lock. While other work has it the commit throws a conflict that <see cref="DatabaseErrors.IsLockBusy"/> recognizes.
    /// Else the job takes the lock when it is claimed.
    /// </summary>
    public bool NeedsLockNow { get; init; }

    /// <summary>The call that hands its lock over to this job.</summary>
    public Guid? LockedBy { get; init; }

    /// <summary>Takes the lock and counts the unfinished jobs of the originator in the same transaction.</summary>
    public bool CheckLimit { get; init; }

    /// <summary>For starts pending in one unit of work. Compare typed JSON as PostgreSQL does, ignoring object member order.</summary>
    internal static bool SameInput(byte[] first, byte[] next)
    {
        if (first.AsSpan().SequenceEqual(next)) return true;
        using var left = System.Text.Json.JsonDocument.Parse(first);
        using var right = System.Text.Json.JsonDocument.Parse(next);
        return System.Text.Json.JsonElement.DeepEquals(left.RootElement, right.RootElement);
    }

    /// <summary>A job that the originator of a call starts.</summary>
    public static JobStart For(CallState call, Definitions.JobDefinition job, object input, Guid? fileId = null) => new()
    {
        Id = Guid.CreateVersion7(),
        Type = job.Name,
        Job = job,
        Version = job.Version,
        MaxFailures = job.MaxFailures,
        Sites = call.Sites.Count == 1 ? call.Sites : [.. call.Sites.Where(job.Sites.Contains)],
        Originator = call.Originator,
        VisitorKeyHash = call.Start.VisitorKeyHash,
        PublicStart = call.Originator.Kind is OriginatorKind.Contact ? job.Public is not null : null,
        Reference = call.Reference,
        TraceId = System.Diagnostics.Activity.Current?.TraceId.ToHexString(),
        Input = job.Input.Write(input),
        SingleKey = job.SingleKeyOf(input),
        IsSingleChecked = job.SingleKey is not null,
        Lock = job.LockOf(input),
        IsLockChecked = job.Exclusive is not null,
        NeedsLockNow = job.Exclusive?.WhenBusy is WhenBusy.Refuse,
        LockedBy = call.LockId,
        // A row that the rule has found belongs to this job only when the call is the one that starts it.
        Record = job.RecordId is { } id ? new RowReference(job.Data.Table!, id(input))
            : job.Data.Target is Definitions.TargetKind.FoundRecord && call.Definition == job && call.Row is { } row ? new RowReference(row.Table, row.Id)
            : null,
        FileId = fileId,
        Information = call.Information,
    };
}

/// <summary>Makes <see cref="PortaqorContext.Jobs"/> for a call. Singleton.</summary>
internal interface IJobsFactory
{
    IJobs Create(CallState call);
}
