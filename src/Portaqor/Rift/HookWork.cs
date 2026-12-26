using System.Text.Json;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Scry;
using Portaqor.Traverse;

namespace Portaqor.Rift;

/// <summary>Runs the handlers of incoming events. Singleton.</summary>
internal sealed partial class HookWork(Registrations registrations, IRedactor redactor) : IWorkSource
{
    public IReadOnlyList<WorkType> Types { get; } =
    [
        .. from caller in registrations.Callers.Values
           from definition in caller.Events.Values
           select new WorkType
           {
               Name = definition.JobType,
               Kind = CallKind.Event,
               TimeLimit = definition.TimeLimit,
               RunAsync = (attempt, cancellationToken) => RunAsync(definition, attempt, redactor, cancellationToken),
           },
    ];

    private static async Task<WorkResult> RunAsync(EventDefinition definition, WorkAttempt attempt, IRedactor redactor, CancellationToken cancellationToken)
    {
        var call = attempt.Call;
        // A deployment may keep the event name while changing the Dataverse message or table it accepts.
        if (definition.Action is { } action && call.Start.EventId?.EndsWith($"|{action.Message}", StringComparison.Ordinal) is not true)
            throw new PortaqorException(ErrorCode.Denied, "The stored action no longer matches this event.");
        var input = call.Input = definition.Input.ReadLenient(attempt.Input, call.Services);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "{Work} starts with {Input}")]
    private static partial void LogInput(ILogger logger, string work, string input);
}
