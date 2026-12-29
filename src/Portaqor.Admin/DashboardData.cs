using Microsoft.Extensions.Hosting;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.Hosting;
using Portaqor.Rift;
using Portaqor.Storage;
using Portaqor.Traverse;

namespace Portaqor.Admin;

/// <summary>
/// Everything is about the whole deployment: this instance knows its own streams and requests, and the others store theirs every 15 seconds.
/// </summary>
internal sealed record DashboardSnapshot(
    DateTimeOffset At, IReadOnlyList<AdminRow> Instances, IReadOnlyList<AdminRow> Queue, IReadOnlyList<AdminRow> Unsupported,
    IReadOnlyList<AdminRow> Active, AdminRow Space, IReadOnlyList<AdminRow> Refusals, IReadOnlyDictionary<string, bool> Dependencies,
    long PausedReceivers, long FailingReceivers, long? Contacts, long? Streams, LiveUsage? Fullest, bool? Delayed, IReadOnlyList<ActivityMinute> Activity)
{
    /// <summary>By the ID of the instance.</summary>
    public IReadOnlyDictionary<Guid, InstanceShare> Shares { get; init; } = new Dictionary<Guid, InstanceShare>();

    /// <summary>Running instances that told about their streams.</summary>
    public int Reporting { get; init; } = 1;

    public IReadOnlyList<ServiceState> Services { get; init; } = [];

    /// <summary>Groups of refused requests before the list was cut.</summary>
    public int RefusalGroups { get; init; }

    /// <summary>Running jobs whose worker has not renewed its lease for more than a minute.</summary>
    public long ExpiredLeases { get; } = Active.Sum(row => row.Number("expired")!.Value);

    public long Queued { get; } = Queue.Sum(row => row.Number("queued")!.Value);

    public long QueuedWebhooks { get; } = Queue.Where(row => row.Text("job_type")!.StartsWith("webhook:", StringComparison.Ordinal)).Sum(row => row.Number("queued")!.Value);

    public long Ready { get; } = Queue.Sum(row => row.Number("ready")!.Value);

    public TimeSpan? OldestReady { get; } = Queue.Max(row => row.Duration("oldest_ready"));

    public long UnsupportedJobs { get; } = Unsupported.Sum(row => row.Number("jobs")!.Value);

    public long Running { get; } = Active.Where(row => row.Text("state") == "running").Sum(row => row.Number("jobs")!.Value);

    public long RunningWebhooks { get; } = Active.Where(row => row.Text("state") == "running").Sum(row => row.Number("webhooks")!.Value);

    public long Waiting { get; } = Active.Where(row => row.Text("state") == "waiting").Sum(row => row.Number("jobs")!.Value);

    public long JobSlots { get; } = Instances.Where(IsWorker).Sum(row => row.Number("job_slots")!.Value);

    public long OccupiedSlots { get; } = Instances.Where(IsWorker).Sum(row => row.Number("running")!.Value);

    public IReadOnlyList<DashboardSignal> Signals { get; init; } = [];

    private static bool IsWorker(AdminRow row) => row.Is("alive") && row.Texts("roles").Contains("Worker", StringComparer.Ordinal);
}

/// <summary>
/// All tabs and site selections on this instance share one read. A closed tab cancels its own wait only.
/// The shared result contains no session, role, query parameters or rendered page.
/// </summary>
internal sealed class DashboardData(
    AdminQueries queries, DependencyStates dependencies, DashboardActivity activity, LiveStreams streams, OutboundFactory outbound, Registrations registrations, IInstance instance,
    PortaqorSettings settings, EngineTimes engine, IHostApplicationLifetime lifetime, TimeProvider time)
{
    private static readonly TimeSpan ShareFor = TimeSpan.FromSeconds(5);

    private readonly Lock _lock = new();
    private Task<Overview>? _reading;
    private long _askedAt;

    public async Task<DashboardSnapshot> ReadAsync(string? environment, string? site, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var shared = await SharedAsync().WaitAsync(cancellationToken);
        var rows = shared.Rows;
        var receivers = rows[6].Where(Selected).ToList();
        var at = time.GetUtcNow();
        // This instance answers for itself. Its stored row is up to 15 seconds old.
        var own = new InstanceReport(streams.Usage(), activity.Report(), outbound.Health());
        var reports = shared.Reports.Where(entry => entry.Key != instance.Id).Append(KeyValuePair.Create(instance.Id, own)).ToDictionary();
        var alive = rows[0].Where(row => row.Is("alive") && row.Id("id") != instance.Id).ToDictionary(row => row.Id("id")!.Value);
        // The pages of an instance that is gone have opened their streams elsewhere. What it answered still counts.
        var living = reports.Where(entry => entry.Key == instance.Id || alive.ContainsKey(entry.Key)).Select(entry => entry.Value).ToList();
        var live = living.Select(report => report.Live).OfType<LiveUsage>().ToList();
        var open = live.SelectMany(usage => usage.Sites).Where(usage => (environment is null || usage.Environment == environment) && (site is null || usage.Site == site)).ToList();
        // A worker opens no streams, and one that has just started has not looked yet.
        var isUnknown = own.Live is null || alive.Values.Any(row => reports.GetValueOrDefault(row.Id("id")!.Value) is { IsKnown: true, Live: null }
            && row.Texts("roles").Contains("Api", StringComparer.Ordinal) && at - row.Time("started_at") > TimeSpan.FromMinutes(1));
        var groups = rows[5].Where(Selected).ToList();
        var snapshot = new DashboardSnapshot(
            at, rows[0], [.. rows[1].Where(Selected)], [.. rows[2].Where(Selected)], [.. rows[3].Where(Selected)],
            rows[4].Single(), [.. groups.Take(100)], shared.Dependencies,
            receivers.Sum(row => row.Number("paused")!.Value), receivers.Sum(row => row.Number("failing")!.Value),
            live.Count == 0 ? null : open.Sum(usage => (long)usage.Contacts), live.Count == 0 ? null : open.Sum(usage => (long)usage.Streams),
            live.MaxBy(usage => (double)usage.Total / usage.Limit), isUnknown ? null : live.Any(usage => usage.Delayed),
            activity.Sum(reports.Values.SelectMany(report => report.Requests ?? []), environment, site, at, alive.Values.Select(row => (DateTimeOffset)row.Time("started_at")!.Value).Append(at).Min()))
        {
            Shares = reports.Where(entry => entry.Value.IsKnown).ToDictionary(entry => entry.Key, entry => Share(entry.Value)),
            Reporting = live.Count,
            RefusalGroups = groups.Count,
            Services = [.. registrations.Services.Keys.Order(StringComparer.Ordinal).Select(name => Service(name, reports.Values, living, at))],
        };
        return snapshot with { Signals = DashboardSignal.Find(snapshot, engine.Lease) };

        InstanceShare Share(InstanceReport report)
        {
            var sites = report.Live?.Sites.Where(usage => (environment is null || usage.Environment == environment) && (site is null || usage.Site == site)).ToList();
            var minutes = activity.Sum(report.Requests ?? [], environment, site, at, DateTimeOffset.MinValue);
            return new InstanceShare(sites?.Sum(usage => (long)usage.Streams), sites?.Sum(usage => (long)usage.Contacts), minutes.Sum(minute => minute.Requests), minutes.Sum(minute => minute.Errors));
        }

        bool Selected(AdminRow row) =>
            (environment is null || row.Text("environment") == environment) && (site is null || row.Text("site") == site);
    }

    private static ServiceState Service(string name, IEnumerable<InstanceReport> reports, IEnumerable<InstanceReport> living, DateTimeOffset at)
    {
        // The report of an instance that is gone keeps its numbers, so an old one is left out.
        var found = reports.SelectMany(report => report.Services ?? []).Where(report => report.Name == name && Latest(report) > at - TimeSpan.FromMinutes(15)).ToList();
        var calls = found.Sum(report => report.Calls);
        return new ServiceState(
            name, calls, found.Sum(report => report.Failures), calls == 0 ? null : (double)found.Sum(report => report.ElapsedMs) / calls, found.Max(report => report.LastFailure),
            // One instance can lose its way to a service that all others reach. When it has stopped, nobody has this problem any more.
            living.SelectMany(report => report.Services ?? []).Any(report => report.Name == name && report.LastFailure > at - TimeSpan.FromMinutes(5) && !(report.LastSuccess > report.LastFailure)));

        static DateTimeOffset? Latest(ServiceReport report) => report.LastFailure > report.LastSuccess || report.LastSuccess is null ? report.LastFailure : report.LastSuccess;
    }

    private Task<Overview> SharedAsync()
    {
        lock (_lock)
        {
            if (_reading is { IsCompleted: false } || _reading is not null && time.GetElapsedTime(_askedAt) < ShareFor) return _reading;
            _askedAt = time.GetTimestamp();
            return _reading = AskAsync();
        }
    }

    private async Task<Overview> AskAsync()
    {
        var checks = dependencies.AskAsync();
        var rows = await queries.OverviewAsync(lifetime.ApplicationStopping, settings.Paused);
        return new Overview(rows, rows[0].ToDictionary(row => row.Id("id")!.Value, InstanceReport.Of), await checks);
    }

    private sealed record Overview(IReadOnlyList<IReadOnlyList<AdminRow>> Rows, IReadOnlyDictionary<Guid, InstanceReport> Reports, IReadOnlyDictionary<string, bool> Dependencies);
}
