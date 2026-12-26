using System.Diagnostics;
using System.Globalization;
using Portaqor.Performance.Lab;

namespace Portaqor.Performance.Endurance;

/// <summary>Breaks one thing every few minutes, in the order of the setting <c>faults</c>, and waits until it is whole again.</summary>
internal sealed class Chaos(Containers containers, Settings settings, HttpClient ledger)
{
    public static readonly IReadOnlyList<string> Kinds = ["throttle", "away", "pg-restart", "pg-kill", "kill", "freeze", "burst", "sink"];

    private readonly Dictionary<string, int> _lives = new(StringComparer.Ordinal);
    private int _kills;
    private int _freezes;

    public List<(string Kind, string Target, double From, double To)> Done { get; } = [];

    /// <summary>How often this instance was started anew: its memory, handles and threads begin again each time.</summary>
    public int Life(string alias)
    {
        lock (_lives) return _lives.GetValueOrDefault(alias);
    }

    /// <summary>Returns when the load has run for <paramref name="duration"/>. Nothing is broken in the last <c>calm</c> of it.</summary>
    public async Task RunAsync(Stopwatch clock, TimeSpan duration, CancellationToken cancellationToken)
    {
        var faults = settings["faults"].Split(',', StringSplitOptions.RemoveEmptyEntries);
        var every = settings.Time("every");
        var last = duration - settings.Time("calm");
        var ended = TimeSpan.Zero;
        for (var i = 0; faults.Length > 0; i++)
        {
            var due = every * (i + 1);
            // Never two at once, and the system gets a moment between them.
            if (ended > TimeSpan.Zero && due < ended + TimeSpan.FromSeconds(10)) due = ended + TimeSpan.FromSeconds(10);
            if (due > last) break;
            if (due > clock.Elapsed) await Task.Delay(due - clock.Elapsed, cancellationToken);
            var from = clock.Elapsed;
            var target = await BreakAsync(faults[i % faults.Length], cancellationToken);
            ended = clock.Elapsed;
            Done.Add((faults[i % faults.Length], target, Math.Round(from.TotalSeconds, 1), Math.Round(ended.TotalSeconds, 1)));
            Console.WriteLine($"  {from:mm\\:ss} to {ended:mm\\:ss} broke: {faults[i % faults.Length]} {target}");
        }

        if (duration > clock.Elapsed) await Task.Delay(duration - clock.Elapsed, cancellationToken);
    }

    private async Task<string> BreakAsync(string kind, CancellationToken cancellationToken)
    {
        Task WaitAsync(string setting) => Task.Delay(settings.Time(setting), cancellationToken);
        async Task BrokeAsync()
        {
            using var answer = await ledger.PostAsync(new Uri($"/control/broke?kind={kind}", UriKind.Relative), null, cancellationToken);
            answer.EnsureSuccessStatusCode();
        }

        var instances = settings.Number("instances");
        switch (kind)
        {
            case "throttle":
                await BrokeAsync();
                await containers.DataverseAsync(HttpMethod.Post, "fault?kind=throttled&retry=5");
                await WaitAsync("throttled");
                await containers.DataverseAsync(HttpMethod.Post, "clear");
                return "Dataverse";
            case "away":
                await BrokeAsync();
                await containers.DataverseAsync(HttpMethod.Post, "available?value=false");
                await WaitAsync("away");
                await containers.DataverseAsync(HttpMethod.Post, "available?value=true");
                return "Dataverse";
            case "sink":
                // The receiver of the webhooks and the outside service of the jobs answer 503. Its waits are those of the product, so a webhook
                // that fails twice is tried again after five minutes.
                await BrokeAsync();
                using (var answer = await ledger.PostAsync(
                    new Uri(string.Create(CultureInfo.InvariantCulture, $"/control/down?seconds={settings.Time("sinkdown").TotalSeconds}"), UriKind.Relative), null, cancellationToken))
                    answer.EnsureSuccessStatusCode();
                await WaitAsync("sinkdown");
                return "receiver";
            case "pg-restart":
                await containers.RestartAsync("postgres");
                await BrokeAsync();
                return "postgres";
            case "pg-kill":
                await containers.KillAsync("postgres");
                // Recorded after the kill: only work accepted before it can have lost its temporary file.
                await BrokeAsync();
                await WaitAsync("pgdown");
                await containers.ResumeAsync("postgres");
                return "postgres";
            case "kill":
            {
                // The first instance is never killed, so that its memory can be followed over the whole run.
                var alias = $"host-{(instances > 1 ? 2 + (_kills++ % (instances - 1)) : 1)}";
                await BrokeAsync();
                await containers.KillAsync(alias);
                lock (_lives) _lives[alias] = _lives.GetValueOrDefault(alias) + 1;
                await WaitAsync("down");
                await containers.ResumeAsync(alias);
                return alias;
            }

            case "freeze":
            {
                // Longer than the lease of a job, so that another instance takes its work over.
                var alias = $"host-{1 + (_freezes++ % instances)}";
                await BrokeAsync();
                await containers.PauseAsync(alias);
                await WaitAsync("frozen");
                await containers.ResumeAsync(alias);
                return alias;
            }

            case "burst":
                await BrokeAsync();
                using (var answer = await ledger.PostAsync(
                    new Uri($"/control/burst?jobs={settings["burstjobs"]}&hooks={settings["bursthooks"]}", UriKind.Relative), null, cancellationToken))
                {
                    answer.EnsureSuccessStatusCode();
                    return await answer.Content.ReadAsStringAsync(cancellationToken);
                }

            default:
                throw new ArgumentException($"There is no fault '{kind}'. There are: {string.Join(", ", Kinds)}.");
        }
    }
}
