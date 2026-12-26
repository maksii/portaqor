using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Scry;

namespace Portaqor.Threshold;

/// <summary>
/// Reads facts again shortly before they are too old, many contacts with one request, so open pages do not ask for each contact alone. It also
/// listens to what other instances have changed.
/// </summary>
internal sealed partial class FactRefresher(
    AccessFacts facts, RegistrationReview review, NestedLinkProbe probe, SiteRegistry registry, StartupState startup, IRedactor redactor, TimeProvider time, ILogger<FactRefresher> logger) : BackgroundService
{
    /// <summary>At most one request for contacts in each round, unless that is not enough.</summary>
    public static readonly TimeSpan Round = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A request may take that long before anybody has to wait for it. A little under two seconds, so that a fact of 30 seconds is read again when
    /// it is 28 seconds old, and not after 26 or 28 by the jitter of the timer.
    /// </summary>
    private static readonly TimeSpan Lead = TimeSpan.FromSeconds(1.9);

    private static readonly TimeSpan ProbeEvery = TimeSpan.FromHours(1);

    private const int MostBatches = 10;

    private IDisposable? _subscription;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _subscription = facts.Listen();
        return base.StartAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _subscription?.Dispose();
        base.Dispose();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(registry.Environments.Select(environment => RunAsync(environment, stoppingToken)));

    /// <summary>
    /// How many batches to send now: as few as keep every batch in time, if each later round sends as few as can be. A batch that is sent before it
    /// must be is sent again sooner: 25 batches of 30-second facts were 1 request a second instead of 25 in 26 seconds.
    /// </summary>
    /// <remarks><c>left</c>: For each batch, the most urgent first, the time until it must have been sent.</remarks>
    internal static int BatchesNow(IReadOnlyList<TimeSpan> left, TimeSpan round)
    {
        for (var each = 1; each <= MostBatches; each++)
        {
            for (var now = 0; now <= each; now++)
            {
                if (IsInTime(now, each)) return Math.Min(now, left.Count);
            }
        }

        return Math.Min(MostBatches, left.Count);

        // "now" batches in this round and "each" in every later one. What is sent now cannot be sent earlier, also when it is late.
        bool IsInTime(int now, int each) => left.Select((time, i) => (Rounds: i < now ? 0 : 1 + ((i - now) / each), Time: time))
            .All(batch => batch.Rounds == 0 || batch.Time >= round * batch.Rounds);
    }

    /// <summary>
    /// The batches of this round: those of <see cref="BatchesNow"/>, and at least their even share of the rounds that a batch lasts, so that they
    /// spread. Without it they stay as bunched as they were first asked, and ten seconds could see a tenth more requests than the average.
    /// </summary>
    /// <remarks><c>owed</c>: What is left of the shares of earlier rounds.</remarks>
    internal static int BatchesSpread(IReadOnlyList<TimeSpan> left, TimeSpan round, ref double owed)
    {
        if (left.Count == 0) return 0;
        // The batch with the most time was read last, so it shows for how many rounds a batch lasts.
        var rounds = Math.Max(0, Math.Floor(left[^1] / round)) + 1;
        owed = Math.Min(owed + (left.Count / rounds), MostBatches);
        var now = Math.Min(Math.Max(BatchesNow(left, round), (int)owed), left.Count);
        owed = Math.Max(0, owed - now);
        return now;
    }

    private async Task RunAsync(EnvironmentRuntime environment, CancellationToken cancellationToken)
    {
        try
        {
            await startup.WaitUntilReadyAsync(cancellationToken);
            using var timer = new PeriodicTimer(Round, time);
            var probedAt = time.GetTimestamp();
            var isFailing = false;
            var owed = new double[Enum.GetValues<PermissionModel>().Length];
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (!startup.IsChecked(environment)) continue;
                try
                {
                    await RefreshAsync(environment, isFailing ? 1 : MostBatches, owed, cancellationToken);
                    isFailing = false;
                    if (time.GetElapsedTime(probedAt) < ProbeEvery) continue;
                    probedAt = time.GetTimestamp();
                    await probe.RunAsync(environment, cancellationToken);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    isFailing = true;
                    // Nobody loses anything: whoever needs a fact that is too old asks for it and hears the reason.
                    LogFailed(logger, environment.Name, redactor.Describe(exception));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The service stops.
        }
    }

    /// <remarks>
    /// <c>most</c>: Batches at once. While Dataverse is away everything becomes too old, and one question is enough to see its return.<br/>
    /// <c>owed</c>: For each permission model, see <see cref="BatchesSpread"/>.
    /// </remarks>
    private async Task RefreshAsync(EnvironmentRuntime environment, int most, double[] owed, CancellationToken cancellationToken)
    {
        var sites = facts.ActiveSites().Where(site => site.Key.Environment == environment && site.Left - Lead < Round).Select(site => site.Key).ToList();
        await Task.WhenAll(sites.Select(site => facts.RefreshSiteAsync(site, cancellationToken)));
        var roles = facts.ActiveRoles().Where(role => role.Key.Environment == environment && role.Left - Lead < Round).Select(role => role.Key).ToList();
        if (roles.Count > 0) await facts.RefreshRolesAsync(roles, cancellationToken);

        // Contacts of both permission models in one request would share their fate, and only one model needs the rights on mapped users.
        var active = facts.ActiveContacts().Where(contact => contact.Key.Site.Environment == environment).ToList();
        await Task.WhenAll(active.GroupBy(contact => contact.Key.Site.Model).Select(async group =>
        {
            var batches = group.OrderBy(contact => contact.Left).Chunk(ContactReader.Most).ToList();
            var now = BatchesSpread([.. batches.Select(batch => batch[0].Left - Lead)], Round, ref owed[(int)group.Key]);
            await Task.WhenAll(batches.Take(Math.Min(now, most)).Select(batch => facts.RefreshContactsAsync([.. batch.Select(contact => contact.Key)], cancellationToken)));
        }));

        if (sites.Count > 0) await review.NoteAsync(environment, TimeSpan.FromHours(1), cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The facts for permission checks of {Environment} could not be refreshed: {Reason}")]
    private static partial void LogFailed(ILogger logger, string environment, string reason);
}
