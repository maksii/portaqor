using Portaqor.Definitions;

namespace Portaqor.Calls;

/// <summary>Makes the context that the handler of a registration expects. The handler casts it, so the pairs here must match the builders.</summary>
internal static class ContextFactory
{
    public static PortaqorContext Create(CallState call) => (call.Kind, call.Definition?.Data.Target) switch
    {
        (CallKind.Operation, TargetKind.None) => new OperationContext(call),
        (CallKind.Operation, TargetKind.Record or TargetKind.FoundRecord) => new RecordContext(call),
        (CallKind.Operation, TargetKind.List) => new ListContext(call),
        (CallKind.Operation, TargetKind.Create) => new CreateContext(call),
        (CallKind.Job, TargetKind.None) => new JobContext(call),
        (CallKind.Job, TargetKind.Record or TargetKind.FoundRecord) => new RecordJobContext(call),
        (CallKind.Job, TargetKind.List) => new ListJobContext(call),
        (CallKind.Job, TargetKind.Create) => new CreateJobContext(call),
        (CallKind.Event, _) => new EventContext(call),
        (CallKind.CatchUp, _) => new WorkContext(call),
        var (kind, target) => throw new InvalidOperationException($"{kind} with {target} runs no handler."),
    };
}
