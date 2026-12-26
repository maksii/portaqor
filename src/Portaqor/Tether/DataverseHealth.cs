using Portaqor.Configuration;
using Portaqor.Hosting;

namespace Portaqor.Tether;

/// <summary>Whether every Dataverse environment answers, and how much of its limits is in use.</summary>
internal sealed class DataverseHealth(DataverseClient client, SiteRegistry sites) : IDependencyHealth
{
    /// <summary>An answer to somebody else counts as well for this time, so a busy service asks nothing extra.</summary>
    private static readonly TimeSpan Recent = TimeSpan.FromSeconds(15);

    /// <summary>Long enough to ask again after a short failure, and shorter than the time that the health page has.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);

    public string Name => "dataverse";

    public IReadOnlyDictionary<string, long> Usage
    {
        get
        {
            var numbers = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var environment in sites.Environments)
            {
                foreach (var purpose in new[] { DataversePurpose.Pages, DataversePurpose.Jobs })
                {
                    var budget = client.Budget(environment, purpose);
                    var prefix = $"dataverse.{environment.Name}.{purpose.ToString().ToLowerInvariant()}";
                    var (running, limit, waiting, pause) = budget.State;
                    numbers[$"{prefix}.running"] = running;
                    numbers[$"{prefix}.limit"] = limit;
                    numbers[$"{prefix}.waiting"] = waiting;
                    numbers[$"{prefix}.pause_seconds"] = (long)Math.Ceiling(pause.TotalSeconds);
                    if (budget.RemainingRequests is { } remaining) numbers[$"{prefix}.remaining_requests"] = remaining;
                }
            }

            return numbers;
        }
    }

    /// <summary>The purposes that have an application user of their own. Both of them have to get answers.</summary>
    private DataversePurpose[] Users(EnvironmentRuntime environment) =>
        ReferenceEquals(client.Budget(environment, DataversePurpose.Pages), client.Budget(environment, DataversePurpose.Jobs))
            ? [DataversePurpose.Pages] : [DataversePurpose.Pages, DataversePurpose.Jobs];

    public async ValueTask<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        // A silent environment throws, which means no.
        await Task.WhenAll(sites.Environments.SelectMany(environment => Users(environment).Select(async purpose =>
        {
            if (HasAnswered()) return;
            try
            {
                await client.WhoAmIAsync(DataverseSender.For(environment, purpose) with { Patience = Patience }, cancellationToken);
            }
            catch when (HasAnswered())
            {
                // It asked for a pause, so it is there.
            }

            bool HasAnswered() => client.LastAnswer(environment, purpose) is { } last && last < Recent;
        })));
        return true;
    }
}
