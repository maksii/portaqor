using System.Collections.Frozen;
using System.Text.Json.Nodes;
using Portaqor.Configuration;

namespace Portaqor.Definitions;

/// <summary>From <c>OnEnded</c>, with the input of the ended job.</summary>
internal delegate Task EndHandler(EndedJobContext context, object input, CancellationToken cancellationToken);

internal sealed record RetrySchedule(TimeSpan[] Delays, double Jitter);

internal sealed record OutageSchedule(Backoff Every, double Jitter)
{
    public static OutageSchedule Default { get; } = new(Backoff.From(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(45)), 0.2);

    public TimeSpan After(int deferrals, TimeSpan? asked)
    {
        var pause = asked ?? Every.First;
        if (asked is null)
        {
            for (var i = 0; i < deferrals && pause < Every.Longest; i++)
                pause = TimeSpan.FromTicks(Math.Min(Every.Longest.Ticks, pause.Ticks * 2));
        }

        return pause * (1 + Jitter * Random.Shared.NextDouble());
    }
}

/// <summary>Runs consumer code. The input has the type of the registration.</summary>
internal delegate Task<object?> CallHandler(PortaqorContext context, object input, CancellationToken cancellationToken);

/// <summary>What operations and jobs have in common. Everything is precompiled; a call uses no reflection.</summary>
internal abstract class CallDefinition
{
    /// <summary>Of a key in <c>OneAtATime</c> and <c>Exclusive</c>.</summary>
    protected const int LongestKey = 200;

    public required string Name { get; init; }

    /// <summary>Sites on which it exists. On every other site it is as unknown as a name nobody registered.</summary>
    public required FrozenSet<SiteRuntime> Sites { get; init; }

    public required DataRules Data { get; init; }

    /// <summary>Field of the input with the ID of the row, for <see cref="TargetKind.Record"/>.</summary>
    public required Func<object, Guid>? RecordId { get; init; }

    public required TimeSpan MaxDecisionAge { get; init; }

    /// <summary>Largest request without the file, in bytes.</summary>
    public required int BodyLimit { get; init; }

    /// <summary>Calls of one contact on one instance.</summary>
    public required int PerMinute { get; init; }

    /// <summary>For an operation the whole call, for a job one attempt.</summary>
    public required TimeSpan TimeLimit { get; init; }

    public required bool AuditRequired { get; init; }

    public AuditLimits Notes { get; init; } = AuditLimits.Default;
    public FailureDisclosure FailureDisclosure { get; init; }

    /// <summary>Null when a signed-in contact is needed.</summary>
    public required PublicRule? Public { get; init; }

    /// <summary>Null when the call takes no file.</summary>
    public required FileRule? File { get; init; }

    /// <summary>Fields for detailed logs.</summary>
    public required Func<object, object?>? Logs { get; init; }

    public required InputContract Input { get; init; }

    public required OutputContract Result { get; init; }

    public required CallHandler Handler { get; init; }

    /// <summary>From <c>Exclusive</c>.</summary>
    public ExclusiveRule? Exclusive { get; init; }

    public abstract string Label { get; }

    /// <summary>The lock that this input needs, or null. The key can name a person, so only its hash leaves this method.</summary>
    public WorkLock? LockOf(object input)
    {
        if (Exclusive?.Key(input) is not { Length: > 0 } key) return null;
        if (key.Length > LongestKey) throw new PortaqorException(ErrorCode.Invalid, $"{Label}: the key of Exclusive has more than {LongestKey} characters.");
        return new WorkLock(Exclusive.Name, Pipeline.KeyHash.Of(Exclusive.Name, key));
    }
}

/// <summary>What <c>Exclusive</c> says. The key is consumer code.</summary>
internal sealed record ExclusiveRule(string Name, Func<object, string?> Key, WhenBusy WhenBusy);

/// <summary>One lock. <c>Hash</c> stands for name and key.</summary>
internal sealed record WorkLock(string Name, byte[] Hash);

/// <summary>An operation, also each of the five file operations.</summary>
internal sealed class OperationDefinition : CallDefinition
{
    /// <summary>
    /// Changes nothing: no idempotency key, and an audit entry only when it is required. Without that it works without PostgreSQL.
    /// </summary>
    public required bool ReadOnly { get; init; }

    public bool SharesRecordCheck { get; init; }

    /// <summary>Only the success is stored for a repeated call, never the result.</summary>
    public bool DiscardsResult { get; init; }

    public TimeSpan? ResultLifetime { get; init; }

    /// <summary>The result of a call is stored until its key expires, and there is something in it.</summary>
    public bool StoresResult => !ReadOnly && !DiscardsResult && !ReturnsFile && Result.Type != typeof(None);

    /// <summary>One of the five file operations. Evaluators do not see their input, because it is a type of Portaqor.</summary>
    public bool IsFileAction { get; init; }

    /// <summary>The version the page has seen. A different current version is a conflict; null or empty is not checked.</summary>
    public required Func<object, string?>? ExpectsVersion { get; init; }

    public bool ReturnsFile => Result.Type == typeof(OutgoingFile);

    public override string Label => $"operation {Name}";
}

/// <summary>A job type of a consumer.</summary>
internal sealed class JobDefinition : CallDefinition
{
    public required int Version { get; init; }

    /// <summary>Oldest version that can still be read.</summary>
    public int OldestVersion => Version - Converters.Count;

    /// <summary>By version, without a gap.</summary>
    public required FrozenDictionary<int, Func<JsonNode, JsonNode>> Converters { get; init; }

    public required bool StartableByPages { get; init; }

    public OutputContract? Progress { get; init; }

    public bool Resubmittable { get; init; }

    /// <summary>What a start asks: <see cref="CallDefinition.Data"/>, and with <c>AllowStart</c> also that rule. An attempt asks only the first.</summary>
    public required DataRules Start { get; init; }

    /// <summary>Who sees the job. A row is checked with Read.</summary>
    public required DataRules Watch { get; init; }

    /// <summary>Who may cancel. A row is checked with the privileges of the job.</summary>
    public required DataRules Cancel { get; init; }

    public required FrozenDictionary<string, JobInputDefinition> Inputs { get; init; }

    public required int MaxFailures { get; init; }

    /// <summary>Running at once for each site. Null: only the general limits.</summary>
    public required int? AtMost { get; init; }

    /// <summary>From <c>OneAtATime</c>. Consumer code.</summary>
    public Func<object, string?>? SingleKey { get; init; }

    public WhenRunning WhenRunning { get; init; }

    /// <summary>From <c>DiscardData</c>. Null: the data stays as long as the job.</summary>
    public JobDataAge? Discards { get; init; }

    /// <summary>From <c>OnEnded</c>.</summary>
    public EndHandler? OnEnded { get; init; }

    /// <summary>Whether the trigger <c>job_end</c> queues work for this type.</summary>
    public bool HasEndWork => OnEnded is not null || Notice is not null;

    /// <summary>From <c>NotifyStarter</c>.</summary>
    public JobNoticeOptions? Notice { get; init; }

    public string[]? UnlockedWaits { get; init; }

    public bool UnlockBeforeEnd { get; init; }

    public bool ReleasesLockFor(string input) => UnlockedWaits is { } names && (names.Length == 0 || names.Contains(input, StringComparer.Ordinal));

    public bool LocksCleanup(JobEnd outcome) => !UnlockBeforeEnd && HandlerFor(outcome) is not null;

    public JobEnd[]? EndOutcomes { get; init; }

    public RetrySchedule? Retry { get; init; }

    public OutageSchedule Outage { get; init; } = OutageSchedule.Default;

    public RetrySchedule? EndRetry { get; init; }

    public int? EndAttempts { get; init; }

    public TimeSpan EndTimeLimit { get; init; } = TimeSpan.FromMinutes(10);

    public int? EndAtMost { get; init; }

    public EndHandler? HandlerFor(JobEnd outcome) => EndOutcomes is null || EndOutcomes.Contains(outcome) ? OnEnded : null;

    public JobNoticeOptions? NoticeFor(JobEnd outcome) => Notice?.Outcomes is null || Notice.Outcomes.Contains(outcome) ? Notice : null;

    /// <summary>From <c>ShownOn</c>: scopes whose followers see the job, each with <see cref="ScopeDefinition.Shown"/>.</summary>
    public IReadOnlyList<ScopeDefinition> ShownOn { get; init; } = [];

    public int LiveProgressBytes { get; init; } = 1024;

    /// <summary>Other sites on which the owner can follow, cancel and answer the job.</summary>
    public required FrozenSet<SiteRuntime> SharedWith { get; init; }

    public override string Label => $"job {Name}";

    /// <summary>What the unique index compares, or null when this input is not limited. The key can name a person, so only its hash leaves this method.</summary>
    public byte[]? SingleKeyOf(object input)
    {
        if (SingleKey?.Invoke(input) is not { Length: > 0 } key) return null;
        if (key.Length > LongestKey) throw new PortaqorException(ErrorCode.Invalid, $"{Label}: the key of OneAtATime has more than {LongestKey} characters.");
        return Pipeline.KeyHash.Of(key);
    }

    /// <summary>
    /// Reads a stored input, converts an older version and validates the result. Throws
    /// <see cref="PortaqorException"/> with <see cref="ErrorCode.Invalid"/>, which fails a job without another attempt.
    /// </summary>
    public object ReadStored(int version, ReadOnlyMemory<byte> json, IServiceProvider services)
    {
        if (version == Version) return Input.ReadLenient(json, services);
        if (!Converters.TryGetValue(version, out var convert)) throw new InvalidOperationException($"{Label} cannot read version {version}.");
        var old = JsonNode.Parse(json.Span) ?? throw new PortaqorException(ErrorCode.Invalid, $"{Label}: the stored input is empty.");
        return Input.ReadLenient(System.Text.Encoding.UTF8.GetBytes(convert(old).ToJsonString()), services);
    }
}

/// <summary>How long an ended job keeps its input, result and messages.</summary>
/// <param name="After">When it has ended in another way than <c>failed</c>.</param>
/// <param name="AfterFailure">Longer, because staff can retry only a job that still has them.</param>
internal readonly record struct JobDataAge(TimeSpan After, TimeSpan AfterFailure);

/// <summary>An input a job can wait for.</summary>
internal sealed record JobInputDefinition(string Name, InputContract Input, DataRules Rules);

/// <summary>The extra rules of a public registration.</summary>
/// <remarks><c>Reference</c>: Field of the input that identifies the record, for the limit of guesses.</remarks>
internal sealed record PublicRule(PublicLimits Limits, Func<object, string?> Reference, BotCheckRule? BotCheck);

/// <remarks>
/// <c>Create</c>: Resolves the check from the services of the call.<br/>
/// <c>Answer</c>: Field of the input with the provider's answer.
/// </remarks>
internal sealed record BotCheckRule(Type Type, Func<IServiceProvider, IBotCheck> Create, Func<object, string?> Answer);

/// <param name="MaxBytes">Largest file.</param>
/// <param name="Extensions">Lower case, with the dot.</param>
/// <param name="Check">Of this registration, beside the scanner of the host.</param>
internal sealed record FileRule(long MaxBytes, FrozenSet<string> Extensions, FileCheckRule? Check = null)
{
    public FileInspection? Inspection { get; init; }
}

/// <remarks><c>Create</c>: Resolves the check from the services of the call.</remarks>
internal sealed record FileCheckRule(Type Type, Func<IServiceProvider, IFileCheck> Create);
