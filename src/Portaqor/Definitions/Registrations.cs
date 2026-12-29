using System.Collections.Frozen;
using Portaqor.Configuration;

namespace Portaqor.Definitions;

/// <summary>Everything that is registered. What is not here does not exist. Immutable after startup.</summary>
internal sealed class Registrations
{
    public required FrozenDictionary<string, OperationDefinition> Operations { get; init; }

    /// <summary>Job types of the consumer. The types of events, catch-up and webhooks are in the other definitions.</summary>
    public required FrozenDictionary<string, JobDefinition> Jobs { get; init; }

    /// <summary>
    /// Job types that <c>Portaqor:Disabled</c> switches off. Nobody can start, see or run their jobs. But stored ones still end, and the promises
    /// about their data stay.
    /// </summary>
    public required FrozenDictionary<string, JobDefinition> DisabledJobs { get; init; }

    /// <summary>Labels of everything that <c>Portaqor:Disabled</c> switches off, with the schedules and events that only start such jobs.</summary>
    public required IReadOnlyList<string> Disabled { get; init; }

    public required FrozenDictionary<string, ScopeDefinition> Scopes { get; init; }

    public required FrozenDictionary<string, MessageDefinition> Messages { get; init; }

    /// <summary>Null where the sender has to name one of several registrations.</summary>
    public required FrozenDictionary<Type, MessageDefinition?> MessagesByType { get; init; }

    public required FrozenDictionary<string, StateDefinition> States { get; init; }

    public required FrozenDictionary<string, CallerDefinition> Callers { get; init; }

    public required FrozenDictionary<string, ServiceDefinition> Services { get; init; }

    public required FrozenDictionary<Type, WebhookDefinition> WebhooksByType { get; init; }

    /// <summary>With those of the catch-ups.</summary>
    public required FrozenDictionary<string, ScheduleDefinition> Schedules { get; init; }

    public required FrozenDictionary<string, CatchUpDefinition> CatchUps { get; init; }

    public required FrozenDictionary<string, FilesDefinition> Files { get; init; }

    /// <summary>Those of the configuration. Threshold compiles them when it knows the metadata.</summary>
    public required FrozenDictionary<string, AccessPathSettings> AccessPaths { get; init; }

    public required FrozenDictionary<string, InformationField> Information { get; init; }

    /// <summary>By table.</summary>
    public required FrozenDictionary<string, StampDefinition> Stamps { get; init; }

    public AuditLimits HandlerNotes { get; init; } = AuditLimits.Default;

    /// <summary>Null when no handler may describe contacts.</summary>
    public required ContactCardDefinition? ContactCards { get; init; }

    public required Func<DataverseTokenRequest, CancellationToken, Task<DataverseToken>> GetDataverseToken { get; init; }

    /// <summary>With those that are switched off, for work on jobs that are stored already.</summary>
    public IEnumerable<JobDefinition> StoredJobs => Jobs.Values.Concat(DisabledJobs.Values);

    /// <summary>Every operation and job that is not switched off.</summary>
    public IEnumerable<CallDefinition> Calls => Operations.Values.Concat<CallDefinition>(Jobs.Values);
}

/// <summary>What <see cref="IContacts"/> tells about a contact.</summary>
/// <param name="Columns">Columns of the table <c>contact</c>.</param>
/// <param name="Options">Cache and request limits.</param>
internal sealed record ContactCardDefinition(FrozenSet<string> Columns, ContactCardOptions Options)
{
    public TimeSpan MaxAge => Options.Cache ? Options.MaxAge : TimeSpan.Zero;
}
