using System.Text.Json;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Scry;
using Portaqor.Tether;
using Portaqor.Traverse;

namespace Portaqor.Rift;

/// <summary>Runs the handlers of incoming events. Singleton.</summary>
internal sealed partial class HookWork(Registrations registrations, IRedactor redactor, IApplicationConnection dataverse) : IWorkSource
{
    public IReadOnlyList<WorkType> Types { get; } =
    [
        .. from caller in registrations.Callers.Values
           from definition in caller.Events.Values
           select new WorkType
           {
               Name = definition.JobType,
               // Leave unmarked Dataverse jobs for workers with the original registration.
               OldestVersion = definition.IsDataverse ? 2 : 1,
               Version = EventDefinition.LatestJobVersion,
               Kind = CallKind.Event,
               FailureDisclosure = definition.FailureDisclosure,
               TimeLimit = definition.TimeLimit,
               RunAsync = (attempt, cancellationToken) => RunAsync(definition, attempt, redactor, dataverse, cancellationToken),
           },
    ];

    private static async Task<WorkResult> RunAsync(EventDefinition definition, WorkAttempt attempt, IRedactor redactor,
        IApplicationConnection dataverse, CancellationToken cancellationToken)
    {
        var call = attempt.Call;
        if (call.Originator.Kind != OriginatorKind.System || call.Originator.Name != definition.Caller)
            throw new PortaqorException(ErrorCode.Denied, "The stored caller no longer matches this event.");
        if (attempt.EventJob != definition.Starts)
            throw new PortaqorException(ErrorCode.Denied, "The stored job destination no longer matches this event.");
        // A deployment may keep the caller and event names while changing the checks at receipt.
        if (attempt.Version == 1)
        {
            if (definition.IsDataverse || string.IsNullOrEmpty(call.Start.EventId) || CouldBeDataverse(call.Start.EventId))
                throw new PermanentJobException("The event kind is unknown. Verify the original registration before retrying on the original worker.");
        }
        else if (attempt.Version != definition.JobVersion)
            throw new PortaqorException(ErrorCode.Denied, "The stored event kind cannot be verified against this registration.");

        if (definition.Action is { } action && call.Start.EventId?.EndsWith($"|{action.Message}", StringComparison.Ordinal) is not true)
            throw new PortaqorException(ErrorCode.Denied, "The stored action no longer matches this event.");
        var input = call.Input = definition.Input.ReadLenient(attempt.Input, call.Services);
        if (definition.IsPlugin)
        {
            var plugin = (IDataversePluginEvent)input;
            if (call.Start.EventId != DataverseMessage.PluginId(plugin) ||
                plugin.OrganizationId != (await dataverse.WhoAmIAsync(call.Site.Environment, cancellationToken)).OrganizationId)
                throw new PortaqorException(ErrorCode.Denied, "The initiating user, organization or request no longer matches the plug-in event.");
        }
        if (definition.Table is { } table && (input is not DataverseChange change || change.Row.Table != table))
            throw new PortaqorException(ErrorCode.Denied, "The stored table no longer matches this event.");
        if (definition.Logs is { } fields && call.IsDetailed)
        {
            var text = redactor.Redact(JsonSerializer.Serialize(fields(input), PortaqorJson.Plain));
            LogInput(call.Logger, call.Name, text);
        }

        await definition.Handler(ContextFactory.Create(call), input, cancellationToken);
        return WorkResult.Done;
    }

    // Every Dataverse ID starts with these three GUIDs. A sender could supply the same ID for an ordinary event,
    // so a version 1 job with this prefix is ambiguous and must not run as either kind.
    private static bool CouldBeDataverse(string id) =>
        id.Split('|', 4) is [var organization, var operation, var step, _]
        && Guid.TryParseExact(organization, "D", out _) && Guid.TryParseExact(operation, "D", out _) && Guid.TryParseExact(step, "D", out _);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Work} starts with {Input}")]
    private static partial void LogInput(ILogger logger, string work, string input);
}
