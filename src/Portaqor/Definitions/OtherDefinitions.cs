using System.Collections.Frozen;
using System.Text.RegularExpressions;
using Cronos;
using Portaqor.Configuration;

namespace Portaqor.Definitions;

internal sealed record ConversationDefinition(
    InputContract Message, int Keep, TimeSpan Idle, ConversationOptions Options, Func<ConversationAddress, ConversationOptions?>? Choose);

internal enum PresenceMode { Off, Counts, Viewers }

/// <summary>Something pages can follow.</summary>
internal sealed class ScopeDefinition
{
    public ConversationDefinition? Conversation { get; init; }

    public TimeSpan? MaxDecisionAge { get; init; }

    public TimeSpan? RecheckEvery { get; init; }

    public PresenceMode Presence { get; init; }

    /// <summary>Followers are told when a contact joins or leaves a key. Never without <see cref="Presence"/>.</summary>
    public bool AnnouncesPresence { get; init; }

    /// <summary>Keep the same viewer on reload, also when the scope does not announce changes.</summary>
    public bool NeedsContinuity { get; init; }

    public bool AnnouncesDetails { get; init; }

    public int MaxDetailBytes { get; init; } = 1024;

    public TimeSpan PollLifetime { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan HiddenPollLifetime { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>What a page may say about its contact. Requires <see cref="PresenceMode.Viewers"/>.</summary>
    public InputContract? Details { get; init; }

    /// <summary>Exact role names the server may reveal, in ordinal order. Never taken from a page.</summary>
    public IReadOnlyList<string> ViewerRoles { get; init; } = [];

    public TimeSpan ViewerRoleAge { get; init; }

    /// <summary>
    /// How long a closed page still counts in a scope that announces changes. A page that follows something else opens its stream again at once, one that
    /// handles these announcements within a second after its connection broke, and a reload can be as quick. The end of a closed tab is told within 2 seconds.
    /// </summary>
    public TimeSpan LeaveAfter { get; init; } = DefaultLeave;

    public static readonly TimeSpan DefaultLeave = TimeSpan.FromMilliseconds(1200);

    /// <summary>With details, readers also see since when somebody is there. That must survive the way to another page of the portal, which loads for some seconds.</summary>
    public static readonly TimeSpan DefaultLeaveWithDetails = TimeSpan.FromSeconds(5);

    public required string Name { get; init; }

    /// <summary>With a table the key is the ID of a row, checked with Read.</summary>
    public required DataRules Data { get; init; }

    public required FrozenSet<SiteRuntime> Sites { get; init; }

    /// <summary>Other sites of the same environment that also get the events. Each one checks its own receivers.</summary>
    public required FrozenSet<SiteRuntime> SharedWith { get; init; }

    /// <summary>
    /// Null for what pages follow. Otherwise the jobs of one type with <c>ShownOn</c> in a scope: the same name, table and sites, and the
    /// rule of the job.
    /// </summary>
    public JobShown? Shown { get; init; }

    /// <summary>One for each job type with <c>ShownOn</c> for this scope. Set once, while the registrations are built.</summary>
    public IReadOnlyList<ScopeDefinition> ShownJobs { get; set; } = [];

    public bool IsOn(SiteRuntime site) => Sites.Contains(site) || SharedWith.Contains(site);

    /// <summary>True when the key has the form that this scope needs.</summary>
    public bool Accepts(ScopeKey key) => Data.Table is null || (Guid.TryParseExact(key.Value, "D", out var id) && id.ToString("D") == key.Value);
}

/// <summary>Jobs of one type that the followers of a scope see.</summary>
/// <param name="Job">Type of the jobs.</param>
/// <param name="Scope">What pages follow. Without its permission nobody sees the jobs either.</param>
internal sealed record JobShown(string Job, ScopeDefinition Scope)
{
    public bool? IncludeStarter { get; init; }

    public int ListLimit { get; init; } = 50;

    /// <summary>Whether pages learn which contact has started a job. Only where the scope lets handlers read the IDs of its viewers.</summary>
    public bool WithStarter => IncludeStarter != false && Scope.Presence is PresenceMode.Viewers;
}

/// <summary>A message for pages.</summary>
/// <remarks><c>Scopes</c>: Empty for broadcasts and for messages to one contact.</remarks>
internal sealed record MessageDefinition(string Name, OutputContract Content, FrozenSet<string> Scopes, bool IsBroadcast, LiveDelivery Delivery, TimeSpan? Lifetime,
    bool Replay, bool IncludeVisitors, bool NamedRecipientsOnly);

/// <summary>Temporary shared state.</summary>
internal sealed record StateDefinition(string Name, OutputContract Content, ScopeDefinition? Scope, StateOptions Options)
{
    public bool EndsWithPresence => Options.EndsWithPresence;

    public TimeSpan ExpiresAfter => Options.ExpiresAfter;

    public bool Durable => Options.Durable;
}

/// <summary>A calling system.</summary>
/// <remarks><c>Sites</c>: In the order of the registration, all of one environment. Its jobs belong to the first.</remarks>
internal sealed record CallerDefinition(
    string Name, CallerSignIn SignIn, CallerSettings Settings, IReadOnlyList<SiteRuntime> Sites, FrozenDictionary<string, EventDefinition> Events);

internal sealed record DataverseActionDefinition(string Message, FrozenSet<string> Parameters);

/// <summary>An incoming event. It runs as the job <see cref="JobType"/>.</summary>
internal sealed class EventDefinition
{
    public int? BodyLimit { get; init; }

    public FailureDisclosure FailureDisclosure { get; init; }

    public required string Name { get; init; }

    public required string Caller { get; init; }

    /// <summary>The body, read leniently. For Dataverse webhooks, a row change or the declared action parameters.</summary>
    public required InputContract Input { get; init; }

    /// <summary>Null when the ID comes from a header or from Rift itself.</summary>
    public required Func<object, string?>? IdField { get; init; }

    public required string? IdHeader { get; init; }

    public required bool IsDataverse { get; init; }

    public bool IsPlugin { get; init; }

    public string? Table { get; init; }

    public DataverseActionDefinition? Action { get; init; }

    public required bool IgnoresOwnChanges { get; init; }

    public required int MaxFailures { get; init; }

    public required TimeSpan TimeLimit { get; init; }

    public required Func<object, object?>? Logs { get; init; }

    public required CallHandler Handler { get; init; }

    public string JobType => WorkNames.Hook(Caller, Name);

    /// <summary>The job selected by Starts. Null for a regular event handler.</summary>
    public string? Starts { get; init; }

    // Versions 2–5 distinguish receipt checks. Versions 6–9 also pin the destination so older workers cannot claim them.
    // Plug-in envelopes have their own receipt checks, with and without a pinned destination.
    public const int LatestJobVersion = 11;

    public int JobVersion => IsPlugin ? (Starts is null ? 10 : 11) : (Starts is null ? 0 : 4) + (this switch
    {
        { IsDataverse: false } => 2,
        { Action: not null } => 5,
        { Table: not null } => 4,
        _ => 3,
    });
}

/// <summary>An outside service.</summary>
/// <param name="Name">Registered name.</param>
/// <param name="SignIn">How Portaqor signs in.</param>
/// <param name="Settings">Address, secrets and limits.</param>
/// <param name="Questions">Path and query, from the root of the server, of each POST that changes nothing.</param>
/// <param name="Changes">Paths where even GET changes something, as <c>ServiceTarget.Change</c> writes them.</param>
internal sealed record ServiceDefinition(string Name, ServiceSignIn SignIn, ServiceSettings Settings, FrozenSet<string> Questions, FrozenSet<string> Changes);

/// <summary>An outgoing webhook type and the configured receivers of it. Each receiver has the job type <c>webhook:{endpoint}</c>.</summary>
internal sealed record WebhookDefinition(string Type, OutputContract Content, IReadOnlyList<WebhookEndpointSettings> Endpoints);

/// <summary>A cron expression that starts a job. Every catch-up has one with its own name.</summary>
/// <remarks>
/// <c>Name</c>: Also the name of the originator.<br/>
/// <c>JobType</c>: Work type to start.<br/>
/// <c>Input</c>: Stored form of the input. Null for a catch-up.<br/>
/// <c>Sites</c>: All of one environment. The job belongs to the first.
/// </remarks>
internal sealed record ScheduleDefinition(
    string Name,
    string Cron,
    CronExpression Expression,
    TimeZoneInfo TimeZone,
    string JobType,
    int JobVersion,
    int MaxFailures,
    byte[]? Input,
    Missed Missed,
    IReadOnlyList<SiteRuntime> Sites)
{
    public static readonly TimeSpan DefaultGrace = TimeSpan.FromMinutes(5);

    public TimeSpan Grace { get; init; } = DefaultGrace;
}

/// <summary>A job that reads the changes of a table. It runs as <see cref="JobType"/>, started by the schedule of the same name.</summary>
internal sealed record CatchUpDefinition(
    string Name, string Table, FrozenSet<string> Reads, IReadOnlyList<SiteRuntime> Sites, CallHandler Handler)
{
    // Version 2 distinguishes full reads from incremental reads in the keys of saved steps.
    public const int JobVersion = 2;

    public string JobType => WorkNames.CatchUp(Name);
}

/// <summary>Files in notes of one table. <see cref="RegistrationsBuilder"/> makes one operation of each allowed action.</summary>
internal sealed class FilesDefinition
{
    public required string Name { get; init; }

    /// <summary>Table of the records.</summary>
    public required string Table { get; init; }

    /// <summary>
    /// True: the portal's permissions on notes decide, and the rules are about the table <c>annotation</c>. False: the rules are
    /// about the record.
    /// </summary>
    public required bool NotesByPortal { get; init; }

    /// <summary>The rule for the notes for each action.</summary>
    public required FrozenDictionary<FileActions, DataRules> Notes { get; init; }

    /// <summary>For upload and replace.</summary>
    public required FileRule? File { get; init; }
}

/// <summary>A field of additional information.</summary>
internal sealed partial record InformationField(string Name, int MaxLength, Regex? Pattern, bool MayContainIds)
{
    /// <summary>
    /// Checks a value and returns what handlers, jobs, logs and audit may see. Without <see cref="MayContainIds"/> every GUID
    /// becomes <c>{id}</c>: a record ID in it was never checked, so nobody should use it. Null means refused.
    /// </summary>
    public string? Accept(string value)
    {
        if (value.Length > MaxLength || value.Any(char.IsControl) || Pattern?.IsMatch(value) == false) return null;
        return MayContainIds ? value : Guids().Replace(value, "{id}");
    }

    [GeneratedRegex("[0-9a-fA-F]{8}(-?[0-9a-fA-F]{4}){3}-?[0-9a-fA-F]{12}", RegexOptions.CultureInvariant)]
    private static partial Regex Guids();
}

/// <summary>Columns of a table that Portaqor fills with the originator.</summary>
internal sealed record StampDefinition(string Table, string? OnCreate, string? OnUpdate);

/// <summary>Names of the work types that Portaqor makes itself. A consumer's job name cannot contain a colon.</summary>
internal static class WorkNames
{
    /// <summary>The system that outgoing webhooks run as, whoever caused them. No caller can have this name.</summary>
    public const string WebhookOriginator = "webhook";

    /// <summary>The system that the work after the end of a job runs as. No caller can have this name.</summary>
    public const string EndedOriginator = "ended";

    public static string Ended(string job) => $"ended:{job}";

    public static string Hook(string caller, string name) => $"hook:{caller}:{name}";

    public static string CatchUp(string name) => $"catchup:{name}";

    public static string Webhook(string endpoint) => $"webhook:{endpoint}";
}
