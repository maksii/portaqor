using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Scry;

namespace Portaqor.Admin;

/// <summary>Completed portal requests and job attempts. A request can spend time on several dependencies.</summary>
internal readonly record struct ActivityMinute(
    DateTimeOffset Start, long Requests, long Errors, long Rejected, long Attempts, long Dataverse, long Database, long Services,
    double? AverageMs, DateTimeOffset? LastError);

/// <summary>
/// One fixed ring per configured site on this instance. Never groups by a name from a request. No database or timer:
/// the minute stamp distinguishes an empty minute from one left over from an earlier turn.
/// </summary>
internal sealed class DashboardActivity(SiteRegistry sites, TimeProvider time) : IRequestActivity, IInstanceActivity
{
    private const int Minutes = 30;

    private readonly long _started = Minute(time.GetUtcNow());
    private readonly Dictionary<SiteRuntime, Counts[]> _history = sites.Sites.ToDictionary(site => site, _ => new Counts[Minutes]);

    public void Record(SiteRuntime site, int? status, CallParts parts)
    {
        if (status is 499 || !_history.TryGetValue(site, out var history)) return;
        lock (history)
        {
            var now = time.GetUtcNow();
            var minute = Minute(now);
            ref var counts = ref history[minute % Minutes];
            if (counts.Stamp != minute) counts = new Counts { Stamp = minute };
            if (status is null)
            {
                counts.Attempts++;
                return;
            }

            counts.Requests++;
            if (status >= 500)
            {
                counts.Errors++;
                counts.LastError = now;
            }
            else if (status >= 400) counts.Rejected++;
            counts.ElapsedMs += parts.Total.TotalMilliseconds;
            if (parts.Dataverse > TimeSpan.Zero) counts.Dataverse++;
            if (parts.Database > TimeSpan.Zero) counts.Database++;
            if (parts.Service > TimeSpan.Zero) counts.Services++;
        }
    }

    public string Name => "requests";

    object IInstanceActivity.Read() => Report();

    /// <summary>The minutes with traffic, by site.</summary>
    public IReadOnlyList<SiteMinutes> Report()
    {
        var first = Minute(time.GetUtcNow()) - Minutes + 1;
        var sites = new List<SiteMinutes>();
        foreach (var (site, history) in _history)
        {
            lock (history)
            {
                var minutes = history.Where(sample => sample.Stamp >= first).Select(sample => new MinuteCounts(
                    sample.Stamp, sample.Requests, sample.Errors, sample.Rejected, sample.Attempts, sample.Dataverse, sample.Database, sample.Services,
                    Math.Round(sample.ElapsedMs, 1), sample.Errors == 0 ? null : sample.LastError)).ToList();
                if (minutes.Count > 0) sites.Add(new SiteMinutes(site.Environment.Name, site.Name, minutes));
            }
        }

        return sites;
    }

    /// <summary>Oldest first. The current minute and the minute of startup may be partial.</summary>
    public IReadOnlyList<ActivityMinute> Read(string? environment, string? site, DateTimeOffset at) => Sum(Report(), environment, site, at, at);

    /// <summary>The same for the reports of several instances.</summary>
    /// <param name="reports">Of every instance, this one included.</param>
    /// <param name="environment">Null: all.</param>
    /// <param name="site">Null: all.</param>
    /// <param name="at">Now.</param>
    /// <param name="since">Start of the oldest of the other instances.</param>
    public IReadOnlyList<ActivityMinute> Sum(IEnumerable<SiteMinutes> reports, string? environment, string? site, DateTimeOffset at, DateTimeOffset since)
    {
        var last = Minute(at);
        var first = Math.Clamp(Math.Min(_started, Minute(since)), last - Minutes + 1, last);
        var totals = new Counts[last - first + 1];
        foreach (var sample in reports.Where(report => report.IsIn(environment, site)).SelectMany(report => report.Minutes))
        {
            // The clocks of two instances can differ by a moment.
            if (sample.Stamp < first || sample.Stamp > last + 1) continue;
            ref var sum = ref totals[Math.Min(sample.Stamp, last) - first];
            sum.Requests += sample.Requests;
            sum.Errors += sample.Errors;
            if (sample.LastError > sum.LastError) sum.LastError = sample.LastError.Value;
            sum.Rejected += sample.Rejected;
            sum.Attempts += sample.Attempts;
            sum.Dataverse += sample.Dataverse;
            sum.Database += sample.Database;
            sum.Services += sample.Services;
            sum.ElapsedMs += sample.ElapsedMs;
        }

        return [.. totals.Select((sum, index) => new ActivityMinute(
            new DateTimeOffset((first + index) * TimeSpan.TicksPerMinute, TimeSpan.Zero), sum.Requests, sum.Errors, sum.Rejected, sum.Attempts,
            sum.Dataverse, sum.Database, sum.Services, sum.Requests == 0 ? null : sum.ElapsedMs / sum.Requests,
            sum.Errors == 0 ? null : sum.LastError))];
    }

    private static long Minute(DateTimeOffset at) => at.UtcTicks / TimeSpan.TicksPerMinute;

    private struct Counts
    {
        public long Stamp, Requests, Errors, Rejected, Attempts, Dataverse, Database, Services;
        public DateTimeOffset LastError;
        public double ElapsedMs;
    }
}
