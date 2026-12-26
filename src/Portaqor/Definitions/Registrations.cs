using System.Collections.Frozen;
using Portaqor.Configuration;

namespace Portaqor.Definitions;

/// <summary>Everything that is registered. What is not here does not exist. Immutable after startup.</summary>
internal sealed class Registrations
{
    public required FrozenDictionary<string, OperationDefinition> Operations { get; init; }

    /// <summary>Job types of the consumer. The types of events, catch-up and webhooks are in the other definitions.</summary>
    public required FrozenDictionary<string, JobDefinition> Jobs { get; init; }

    public required FrozenDictionary<string, ScopeDefinition> Scopes { get; init; }

    public required FrozenDictionary<string, MessageDefinition> Messages { get; init; }

    public required FrozenDictionary<Type, MessageDefinition> MessagesByType { get; init; }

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

    public required Func<DataverseTokenRequest, CancellationToken, Task<DataverseToken>> GetDataverseToken { get; init; }

    /// <summary>Every operation and job.</summary>
    public IEnumerable<CallDefinition> Calls => Operations.Values.Concat<CallDefinition>(Jobs.Values);
}
