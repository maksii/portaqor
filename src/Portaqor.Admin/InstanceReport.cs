using System.Text.Json;
using Portaqor.Echo;
using Portaqor.Rift;

namespace Portaqor.Admin;

/// <summary>One minute of requests and job attempts on one instance.</summary>
/// <param name="Stamp">Minutes since the year 1.</param>
/// <param name="Requests">Completed requests.</param>
/// <param name="Errors">Those with a status from 500.</param>
/// <param name="Rejected">Those with a status from 400 to 499.</param>
/// <param name="Attempts">Job attempts.</param>
/// <param name="Dataverse">Requests that asked Dataverse.</param>
/// <param name="Database">Requests that used PostgreSQL.</param>
/// <param name="Services">Requests that called another service.</param>
/// <param name="ElapsedMs">Time of all requests together.</param>
/// <param name="LastError">Null without an error.</param>
internal sealed record MinuteCounts(
    long Stamp, long Requests, long Errors, long Rejected, long Attempts, long Dataverse, long Database, long Services, double ElapsedMs, DateTimeOffset? LastError);

internal sealed record SiteMinutes(string Environment, string Site, IReadOnlyList<MinuteCounts> Minutes)
{
    public bool IsIn(string? environment, string? site) => (environment is null || environment == Environment) && (site is null || site == Site);
}

/// <summary>What an instance tells about its last minutes. A version before 1.1.2 tells nothing, and one of a later version may tell more.</summary>
internal sealed record InstanceReport(LiveUsage? Live = null, IReadOnlyList<SiteMinutes>? Requests = null, IReadOnlyList<ServiceReport>? Services = null)
{
    /// <summary>False for a version that does not report. Its numbers are missing, and that is no fault.</summary>
    public bool IsKnown { get; init; } = true;

    /// <summary>JSON can leave out what the types promise. One such row must not take the overview away from everybody.</summary>
    private bool IsWhole => Live is not { Sites: null } && Live?.Sites.Any(site => site is null) is not true
        && Requests?.Any(site => site is not { Environment: not null, Site: not null, Minutes: not null } || site.Minutes.Any(minute => minute is null)) is not true
        && Services?.Any(service => service is not { Name: not null }) is not true;

    public static InstanceReport Of(AdminRow row)
    {
        if (row.Json("activity") is not { ValueKind: JsonValueKind.Object } json || !json.TryGetProperty("requests", out _)) return new InstanceReport { IsKnown = false };
        try
        {
            var report = json.Deserialize<InstanceReport>(JsonSerializerOptions.Web)!;
            return report.IsWhole ? report : new InstanceReport { IsKnown = false };
        }
        catch (JsonException)
        {
            return new InstanceReport { IsKnown = false };
        }
    }
}

/// <summary>What one instance did for the selected sites.</summary>
internal sealed record InstanceShare(long? Streams, long? Contacts, long Requests, long Errors);

/// <summary>A named service, over all instances.</summary>
/// <param name="Name">Of the registration.</param>
/// <param name="Calls">In the last 15 minutes.</param>
/// <param name="Failures">How many of them failed.</param>
/// <param name="AverageMs">Null without a call.</param>
/// <param name="LastFailure">On any instance.</param>
/// <param name="IsFailing">The last call of some instance failed, and not long ago.</param>
internal sealed record ServiceState(string Name, long Calls, long Failures, double? AverageMs, DateTimeOffset? LastFailure, bool IsFailing);
