using Portaqor.Calls;
using Portaqor.Definitions;

namespace Portaqor.Traverse;

/// <summary>The jobs that the consumer registers.</summary>
internal sealed class ConsumerJobs(Registrations registrations) : IWorkSource
{
    public IReadOnlyList<WorkType> Types { get; } = [.. registrations.Jobs.Values.Select(Create)];

    private static WorkType Create(JobDefinition job) => new()
    {
        Name = job.Name,
        OldestVersion = job.OldestVersion,
        Version = job.Version,
        Kind = CallKind.Job,
        Definition = job,
        AtMostPerSite = job.AtMost,
        TimeLimit = job.TimeLimit,
        Outage = job.Outage,
        Delays = job.Retry?.Delays ?? WorkType.DefaultDelays,
        Jitter = job.Retry?.Jitter ?? WorkType.DefaultJitter,
        // The engine has read the input and decided about the access before.
        RunAsync = async (attempt, cancellationToken) =>
            new WorkResult { Result = job.Result.Write(await job.Handler(ContextFactory.Create(attempt.Call), attempt.Call.Input!, cancellationToken)) },
    };
}
