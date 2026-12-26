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
        var input = call.Input = definition.Input.ReadLenient(attempt.Input, call.Services);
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
