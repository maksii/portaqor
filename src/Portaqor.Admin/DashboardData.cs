using Microsoft.Extensions.Hosting;
using Portaqor.Configuration;
using Portaqor.Echo;
using Portaqor.Hosting;
using Portaqor.Traverse;

namespace Portaqor.Admin;

/// <summary>Jobs and receivers are shared across the deployment. Streams and activity belong to the serving instance.</summary>
internal sealed record DashboardSnapshot(
    DateTimeOffset At, IReadOnlyList<AdminRow> Instances, IReadOnlyList<AdminRow> Queue, IReadOnlyList<AdminRow> Unsupported,
    IReadOnlyList<AdminRow> Active, AdminRow Space, IReadOnlyList<AdminRow> Refusals, IReadOnlyDictionary<string, bool> Dependencies,
    long PausedReceivers, long FailingReceivers, int? Contacts, int? Streams, int? TotalStreams, bool? Delayed, IReadOnlyList<ActivityMinute> Activity)
{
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
    AdminQueries queries, DependencyStates dependencies, DashboardActivity activity, LiveStreams streams,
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
        var live = streams.Usage(environment, site);
        var at = time.GetUtcNow();
        var snapshot = new DashboardSnapshot(
            at, rows[0], [.. rows[1].Where(Selected)], [.. rows[2].Where(Selected)], [.. rows[3].Where(Selected)],
            rows[4].Single(), [.. rows[5].Where(Selected).Take(100)], shared.Dependencies,
            receivers.Sum(row => row.Number("paused")!.Value), receivers.Sum(row => row.Number("failing")!.Value),
            live?.Contacts, live?.Streams, live?.Total, live?.Delayed, activity.Read(environment, site, at));
        return snapshot with { Signals = DashboardSignal.Find(snapshot, settings.Live.StreamsPerInstance, engine.Lease) };

        bool Selected(AdminRow row) =>
            (environment is null || row.Text("environment") == environment) && (site is null || row.Text("site") == site);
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
        return new Overview(rows, await checks);
    }

    private sealed record Overview(IReadOnlyList<IReadOnlyList<AdminRow>> Rows, IReadOnlyDictionary<string, bool> Dependencies);
}
