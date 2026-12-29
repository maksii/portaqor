using System.Text.Json.Nodes;

namespace Portaqor.Definitions;

internal readonly record struct AuditLimits(int Count, int Characters)
{
    public static readonly AuditLimits Default = new(20, 500);

    public bool Valid => Count >= 0 && Count <= Default.Count && Characters >= 8 && Characters <= Default.Characters;

    public AuditLimits Tighten(AuditLimits? limit) => limit is { } other
        ? new(Math.Min(Count, other.Count), Math.Min(Characters, other.Characters)) : this;
}

internal enum DraftKind
{
    Operation,
    Job,
    Files,
}

/// <summary>What the builders write down. A method that may be used once is noted here: the last call would otherwise win without a word.</summary>
internal abstract class Draft<TSelf> where TSelf : Draft<TSelf>
{
    private readonly HashSet<string> _set = [];

    public List<string> Problems { get; } = [];

    public TSelf Once(string method)
    {
        if (!_set.Add(method)) Problems.Add($"{method} is called twice.");
        return (TSelf)this;
    }
}

/// <summary>
/// What the public builders write down for an operation, a job or files. Nothing is judged here except a method that is called
/// twice; <see cref="RegistrationsBuilder"/> judges everything at once and makes the immutable definition.
/// </summary>
internal sealed class CallDraft(PortaqorBuilder owner, DraftKind kind, string name) : Draft<CallDraft>
{
    public PortaqorBuilder Owner { get; } = owner;

    public DraftKind Kind { get; } = kind;

    public string Name { get; } = name;

    public string Label { get; } = kind switch { DraftKind.Operation => $"operation {name}", DraftKind.Job => $"job {name}", _ => $"files {name}" };

    public TargetKind? Target { get; set; }

    public string? Table { get; set; }

    public string? Reason { get; set; }

    public Privilege Privilege { get; set; }

    /// <summary>What <c>RequiresAlso</c> names.</summary>
    public Privilege? Also { get; set; }

    public Func<object, Guid>? RecordId { get; set; }

    public Rule? Rule { get; private set; }

    public string[]? Sites { get; set; }

    public TimeSpan? MaxDecisionAge { get; set; }

    public TimeSpan? MaxRecordAge { get; set; }

    public int? BodyKb { get; set; }

    public int? PerMinute { get; set; }

    public TimeSpan? TimeLimit { get; set; }

    public AuditLimits? NoteLimits { get; set; }

    public TimeSpan? ReplayFor => Owner.ResultLifetime is { } limit && (ResultLifetime is null || limit < ResultLifetime)
        ? limit : ResultLifetime;

    public TimeSpan? ResultLifetime { get; set; }

    public bool AuditRequired { get; set; }

    public FailureDisclosure FailureDisclosure { get; set; }

    public FileInspection? Inspection { get; set; }

    public List<string> Reads { get; } = [];

    public List<(string Table, string Column)> ReadsFrom { get; } = [];

    public List<string> Writes { get; } = [];

    public List<LinkDraft> Lookups { get; } = [];

    public List<LinkDraft> Links { get; } = [];

    public List<string> ChangesAccess { get; } = [];

    public bool DeletesChildRows { get; set; }

    public UnderRule? Under { get; set; }

    public PublicLimits? PublicLimits { get; set; }

    public Func<object, string?>? Reference { get; set; }

    public BotCheckRule? BotCheck { get; set; }

    public (int MaxMb, string[] Extensions)? File { get; set; }

    public FileCheckRule? FileCheck { get; set; }

    public Func<object, object?>? Logs { get; set; }

    public Func<object, string?>? ExpectsVersion { get; set; }

    /// <summary>From <c>Exclusive</c>.</summary>
    public ExclusiveRule? Exclusive { get; set; }

    public bool ReadOnly { get; set; }

    public bool SharesRecordCheck { get; set; }

    /// <summary>Null when neither <c>DiscardResult</c> nor <c>KeepResult</c> was called, nor their counterparts of a job. Then the host decides.</summary>
    public bool? DiscardsResult { get; set; }

    public Type InputType { get; init; } = typeof(None);

    public Type ResultType { get; init; } = typeof(None);

    public CallHandler? Handler { get; private set; }

    // Jobs
    public int Version { get; init; } = 1;

    public bool StartableByPages { get; set; }

    public Type? Progress { get; set; }

    public Rule? Watch { get; private set; }

    public Rule? Cancel { get; private set; }

    /// <summary>From <c>AllowStart</c>.</summary>
    public Rule? Start { get; private set; }

    public List<(string Name, Type Type, Rule? Rule)> Inputs { get; } = [];

    public int? Attempts { get; set; }

    public bool Resubmittable { get; set; }

    public int? AtMost { get; set; }

    public Func<object, string?>? SingleKey { get; set; }

    public WhenRunning WhenRunning { get; set; }

    /// <summary>From <c>DiscardData</c>. <see cref="DiscardsResult"/> says whether it, <c>KeepData</c> or neither was called.</summary>
    public (TimeSpan? After, TimeSpan? AfterFailure) DataAge { get; set; }

    public List<(int Version, Func<JsonNode, JsonNode> Convert)> Converters { get; } = [];

    public string[] SharedWith { get; set; } = [];

    public string[]? UnlockedWaits { get; set; }

    public bool UnlockBeforeEnd { get; set; }

    public EndHandler? OnEnded { get; set; }

    /// <summary>From <c>ShownOn</c>.</summary>
    public List<(string Scope, Rule Rule, bool? IncludeStarter, int ListLimit)> ShownOn { get; } = [];

    public int LiveProgressBytes { get; set; } = 1024;

    /// <summary>From <c>NotifyStarter</c>.</summary>
    public JobNoticeOptions? Notice { get; set; }

    public JobEnd[]? EndOutcomes { get; set; }

    public RetrySchedule? Retry { get; set; }

    public OutageSchedule? Outage { get; set; }

    public RetrySchedule? EndRetry { get; set; }

    public int? EndAttempts { get; set; }

    public TimeSpan? EndTimeLimit { get; set; }

    public int? EndAtMost { get; set; }

    // Files
    public Rule? Notes { get; private set; }

    public FileActions Actions { get; set; }

    public string? ChangeScope { get; set; }

    public void SetRule(Rule rule) => Rule = Owner.Use(rule);

    public void SetWatch(Rule rule) => Watch = Owner.Use(rule);

    public void SetStart(Rule rule) => Start = Owner.Use(rule);

    public void SetCancel(Rule rule) => Cancel = Owner.Use(rule);

    public void SetNotes(Rule rule) => Notes = Owner.Use(rule);

    public void SetHandler(CallHandler handler)
    {
        Once("Handle");
        Handler = handler;
    }
}

internal sealed record LinkDraft(string Name, string Table, Func<object, Guid?>? Id, Rule? Rule);

/// <summary>What <see cref="ScopeBuilder"/> writes down.</summary>
internal sealed class ScopeDraft(string name) : Draft<ScopeDraft>
{
    public TimeSpan? MaxDecisionAge { get; set; }

    public TimeSpan? MaxRecordAge { get; set; }

    public TimeSpan? RecheckEvery { get; set; }

    public PresenceMode Presence { get; set; }

    public bool AnnouncesPresence { get; set; }

    public (Type Message, int Keep, TimeSpan Idle, ConversationOptions Options, Func<ConversationAddress, ConversationOptions?>? Choose)? Conversation { get; set; }

    public Type? Details { get; set; }

    public (TimeSpan MaxAge, string[] Names)? ViewerRoles { get; set; }

    public bool AnnouncesDetails { get; set; }

    public int MaxDetailBytes { get; set; } = 1024;

    public (TimeSpan Foreground, TimeSpan Hidden)? PollPresence { get; set; }

    public TimeSpan? LeaveAfter { get; set; }

    /// <summary>What <c>RequiresAlso</c> names.</summary>
    public Privilege? Also { get; set; }

    public string Name { get; } = name;

    public string? Table { get; set; }

    public string? Reason { get; set; }

    public Rule? Rule { get; set; }

    public string[]? Sites { get; set; }

    public string[] SharedWith { get; set; } = [];
}

/// <summary>What <see cref="ScheduleBuilder"/> writes down.</summary>
internal sealed class ScheduleDraft(string name, string cron, string timeZone) : Draft<ScheduleDraft>
{
    public string Name { get; } = name;

    public string Cron { get; } = cron;

    public string TimeZone { get; } = timeZone;

    public string? Job { get; set; }

    public object? Input { get; set; }

    public Missed Missed { get; set; }

    public TimeSpan? Grace { get; set; }

    public string[]? Sites { get; set; }
}

/// <summary>What <see cref="CallerBuilder"/> writes down.</summary>
internal sealed class CallerDraft(PortaqorBuilder owner, string name, CallerSignIn signIn) : Draft<CallerDraft>
{
    public PortaqorBuilder Owner { get; } = owner;

    public string Name { get; } = name;

    public CallerSignIn SignIn { get; } = signIn;

    public string[]? Sites { get; set; }

    public List<EventDraft> Events { get; } = [];
}

/// <summary>What <see cref="EventBuilder{TEvent}"/> writes down.</summary>
internal sealed class EventDraft(CallerDraft caller, string name, Type type) : Draft<EventDraft>
{
    public CallerDraft Caller { get; } = caller;

    public int? BodyKb { get; set; }

    public FailureDisclosure FailureDisclosure { get; set; }

    public string Name { get; } = name;

    public Type Type { get; } = type;

    public bool IsDataverse { get; init; }

    public bool IsPlugin { get; init; }

    public string? Table { get; init; }

    public string? ActionMessage { get; init; }

    public bool IgnoresOwnChanges { get; init; }

    public Func<object, string?>? IdField { get; set; }

    public string? IdHeader { get; set; }

    public (string Job, Type Input, CallHandler Handler)? Starts { get; set; }

    public int? Attempts { get; set; }

    public TimeSpan? TimeLimit { get; set; }

    public Func<object, object?>? Logs { get; set; }

    public CallHandler? Handler { get; set; }
}

/// <summary>What <see cref="CatchUpBuilder"/> writes down.</summary>
internal sealed class CatchUpDraft(PortaqorBuilder owner, string name, string table) : Draft<CatchUpDraft>
{
    public PortaqorBuilder Owner { get; } = owner;

    public string Name { get; } = name;

    public string Table { get; } = table;

    public List<string> Reads { get; } = [];

    public string? Cron { get; set; }

    public string TimeZone { get; set; } = "UTC";

    public string[]? Sites { get; set; }

    public CallHandler? Handler { get; set; }
}

internal sealed record StateDraft(string Name, Type Type, string? Scope)
{
    public required StateOptions Options { get; set; }
}

internal sealed record MessageDraft(string Name, Type Type, string[] Scopes, bool IsBroadcast, LiveDelivery Delivery)
{
    public TimeSpan? Lifetime { get; init; }

    public bool Replay { get; init; } = true;

    public bool IncludeVisitors { get; init; }

    public bool NamedRecipientsOnly { get; init; }
}
