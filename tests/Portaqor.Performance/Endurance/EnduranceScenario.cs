using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Portaqor.Performance.Lab;
using Portaqor.TestKit;

namespace Portaqor.Performance.Endurance;

/// <summary>
/// Mixed load with failures on three instances: calls, public calls, streams, jobs, schedules, events in both directions, uploads and
/// catch-up, while something breaks every few minutes. It fails when accepted work is lost or done twice, or when memory or size still grow at the end.
/// </summary>
internal static class EnduranceScenario
{
    private static readonly JsonSerializerOptions Indented = new(JsonSerializerOptions.Web) { WriteIndented = true };

    public static readonly Scenario Definition = new(
        "endurance", "Mixed load with failures: nothing lost or done twice, and nothing keeps growing", Settings(), RunAsync);

    private static Dictionary<string, string> Settings()
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["instances"] = "3",
            // The load, then the time in which everything accepted must finish. Together at most one hour.
            ["duration"] = "52m",
            ["drain"] = "7m",
            ["sample"] = "60s",
            // One fault at a time, none in the last part of the load.
            ["every"] = "3m",
            ["calm"] = "3m",
            ["faults"] = "throttle,away,pg-restart,burst,kill,pg-kill,freeze,sink",
            ["throttled"] = "30s",
            ["away"] = "45s",
            ["pgdown"] = "5s",
            ["down"] = "20s",
            ["frozen"] = "75s",
            ["sinkdown"] = "30s",
            ["burstjobs"] = "600",
            ["bursthooks"] = "300",
            // Pieces of work a second.
            ["calls"] = "20",
            ["creates"] = "2",
            ["public"] = "3",
            ["jobs"] = "3",
            ["uploads"] = "0.2",
            ["hooks"] = "3",
            ["changes"] = "0.5",
            ["notify"] = "2",
            ["streams"] = "100",
            // 1: delete one accepted job from the database, to prove that the ledger sees it.
            ["lose"] = "0",
            // Short retention, so that the clean-up runs many times inside the run.
            ["env.Perf__Endurance"] = "true",
            ["env.Portaqor__Retention__Jobs"] = "00:05:00",
            ["env.Portaqor__Retention__Audit"] = "00:05:00",
            ["env.Portaqor__Retention__Problems"] = "00:05:00",
            ["env.Portaqor__Retention__Deliveries"] = "00:05:00",
            ["env.Portaqor__Retention__EventKeys"] = "00:05:00",
            ["env.Portaqor__Retention__RequestKeys"] = "00:05:00",
            ["env.Portaqor__Retention__VisitorJobKeys"] = "00:05:00",
            ["env.Portaqor__Retention__StreamEvents"] = "00:02:00",
            ["env.Portaqor__Retention__TemporaryFiles"] = "00:10:00",
            ["env.Logging__LogLevel__Default"] = "Warning",
            ["env.Portaqor__Callers__shop__Secrets"] = Protocol.CallerSecret,
            ["env.Portaqor__Services__sink__Url"] = $"http://{Protocol.Ledger}:{Protocol.LedgerPort}/service/",
            ["env.Portaqor__Services__sink__MaxParallel"] = "64",
            ["env.Portaqor__WebhookEndpoints__ledger__Url"] = $"http://{Protocol.Ledger}:{Protocol.LedgerPort}/webhooks",
            ["env.Portaqor__WebhookEndpoints__ledger__Types__0"] = "perf.done",
            ["env.Portaqor__WebhookEndpoints__ledger__Secrets"] = Protocol.ReceiverSecret,
        };
        // The networks of Docker.
        string[] networks = ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"];
        for (var i = 0; i < networks.Length; i++)
        {
            settings[$"env.Portaqor__Services__sink__AllowedNetworks__{i}"] = networks[i];
            settings[$"env.Portaqor__WebhookEndpoints__ledger__AllowedNetworks__{i}"] = networks[i];
        }

        return settings;
    }

    private static async Task RunAsync(Containers containers, Settings settings, Report report)
    {
        var duration = settings.Time("duration");
        var drain = settings.Time("drain");
        if (duration + drain > TimeSpan.FromHours(1)) throw new ArgumentException("The load and the drain together are at most one hour.");

        List<string> command = ["ledger", $"bases={string.Join(',', containers.Instances)}", "contacts=/load/contacts.json", $"dataverse={Containers.DataverseControl}"];
        foreach (var name in new[] { "calls", "creates", "public", "jobs", "uploads", "hooks", "changes", "notify", "streams" }) command.Add($"{name}={settings[name]}");
        var address = await containers.StartRoleAsync(Protocol.Ledger, Protocol.LedgerPort, command);
        using var ledger = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = address, Timeout = TimeSpan.FromMinutes(8) };
        var chaos = new Chaos(containers, settings, ledger);
        var sampling = new Sampling(containers, settings, chaos);

        JsonNode result = null!;
        var drained = TimeSpan.Zero;
        var dead = 0;
        await containers.MeasureAsync(report, async () =>
        {
            await PostAsync(ledger, "/control/start");
            var clock = Stopwatch.StartNew();
            using var stop = new CancellationTokenSource();
            var samples = sampling.RunAsync(clock, stop.Token);
            try
            {
                if (settings.Number("lose") > 0) await LoseAsync(containers, ledger);
                await chaos.RunAsync(clock, duration, CancellationToken.None);
                await PostAsync(ledger, "/control/stop");

                var from = clock.Elapsed;
                while (true)
                {
                    var status = await ledger.GetFromJsonAsync<JsonNode>("/control/status");
                    var (inFlight, open, changes) = (status!["inFlight"]!.GetValue<int>(), status["open"]!.GetValue<int>(), status["changes"]!.GetValue<int>());
                    drained = clock.Elapsed - from;
                    if (inFlight == 0 && open == 0 && changes == 0) break;
                    if (drained >= drain)
                    {
                        Console.WriteLine($"  after the drain of {drain}: {inFlight} requests in flight, {open} pieces of work and {changes} changes not finished");
                        break;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(2));
                }

                Console.WriteLine($"  drained after {drained.TotalSeconds:0} s");
                dead = (await PostAsync(ledger, "/control/probe"))!["dead"]!.GetValue<int>();
                result = (await ledger.GetFromJsonAsync<JsonNode>("/control/report"))!;
            }
            finally
            {
                await stop.CancelAsync();
                await samples;
            }
        });

        var unfinished = await containers.SqlAsync("SELECT count(*) FROM portaqor.job WHERE finished_at IS NULL AND job_type NOT LIKE 'catchup:%' AND job_type <> 'endure.tick'");
        var ended = await containers.SqlAsync(
            "SELECT job_type, state, coalesce(error_code, ''), count(*) FROM portaqor.job WHERE state <> 'succeeded' GROUP BY 1, 2, 3 ORDER BY 1, 2, 3");
        Write(containers.Folder, chaos, sampling, result);
        Metrics(report, chaos, sampling, result, duration, drained, dead);
        report.Add(new Metric("database.jobs_open", double.Parse(unfinished, CultureInfo.InvariantCulture), "jobs", Better.None));
        if (ended.Length > 0) Console.WriteLine($"  jobs in the database that did not succeed (type|state|code|count):\n{ended}");
    }

    private static async Task<JsonNode?> PostAsync(HttpClient ledger, string path)
    {
        using var response = await ledger.PostAsync(new Uri(path, UriKind.Relative), null);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync();
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    /// <summary>Takes an accepted job out of the database while its handler still waits: it is lost, and the ledger must say so.</summary>
    private static async Task LoseAsync(Containers containers, HttpClient ledger)
    {
        await Task.Delay(TimeSpan.FromSeconds(5));
        var job = await PostAsync(ledger, "/control/lose");
        var id = job!["id"]!.GetValue<Guid>();
        var deleted = await containers.SqlAsync($"DELETE FROM portaqor.job WHERE id = '{id:D}' RETURNING id");
        if (!deleted.Contains(id.ToString("D"), StringComparison.Ordinal)) throw new InvalidOperationException($"The job {id} was not there to be lost.");
        Console.WriteLine($"  lost on purpose: job {id} ({job["marker"]})");
    }

    private static void Metrics(
        Report report, Chaos chaos, Sampling sampling, JsonNode result, TimeSpan duration, TimeSpan drained, int dead)
    {
        var accounts = result["accounts"]!;
        double Value(JsonNode node, string name) => node[name]!.GetValue<double>();
        foreach (var (kind, count) in accounts["accepted"]!.AsObject()) report.Add(new Metric($"accepted.{kind}", count!.GetValue<double>(), "work", Better.None));
        report.Add(new Metric("changes.created", Value(accounts, "changesCreated"), "rows", Better.None));
        report.Add(new Metric("ledger.lost", Value(accounts, "lostTotal"), "work", Better.Lower, Target: 0));
        report.Add(new Metric("ledger.twice", Value(accounts, "twiceTotal"), "work", Better.Lower, Target: 0));
        report.Add(new Metric("ledger.unfinished", Value(accounts, "unfinished"), "work", Better.Lower, Target: 0));
        report.Add(new Metric("ledger.files_lost_and_said", Value(accounts, "filesLostAndSaid"), "work", Better.None));
        report.Add(new Metric("ledger.repeated_effects", Value(accounts, "repeatedEffects"), "effects", Better.None));
        report.Add(new Metric("ledger.late_effects", Value(accounts, "lateEffects"), "effects", Better.None));
        report.Add(new Metric("schedule.runs", Value(accounts, "ticks"), "runs", Better.None));
        report.Add(new Metric("schedule.due", Math.Ceiling((duration + drained).TotalMinutes), "runs", Better.None));

        var events = result["events"]!;
        report.Add(new Metric("events.expected", Value(events, "expected"), "events", Better.None));
        report.Add(new Metric("events.missing", Value(events, "missing"), "events", Better.Lower, Target: 0));
        report.Add(new Metric("events.resets", Value(events, "resets"), "resets", Better.None));
        report.Add(new Metric("streams.dead", dead, "streams", Better.Lower, Target: 0));
        report.Add(new Metric("faults", chaos.Done.Count, "faults", Better.None));
        report.Add(new Metric("drain", Math.Round(drained.TotalSeconds), "s", Better.None));
        report.Add(new Metric("sample.gaps", sampling.Gaps, "samples", Better.None));

        // Failures of the load while something was broken are expected; they are reported, not judged.
        var counts = result["counts"]!.AsObject();
        foreach (var (name, count) in counts) report.Add(new Metric($"load.{name}", count!.GetValue<double>(), "", Better.None));

        // The last thirty minutes of the load, or its last 60 % when it was shorter.
        var window = Math.Min(1800, duration.TotalSeconds * 0.6);
        // A shorter window would only measure the warm-up.
        var judged = window >= 600;
        var trends = sampling.Trends(duration.TotalSeconds - window, duration.TotalSeconds).ToList();
        foreach (var (name, unit, trend) in trends)
        {
            var certain = Math.Round(trend.Certain, 2);
            report.Add(judged
                ? new Metric($"growth.{name}", certain, unit, Better.Lower, Target: Math.Round(trend.Allowed, 2), Slack: trend.Allowed)
                : new Metric($"growth.{name}", certain, unit, Better.None));
        }

        // Every sample is in endurance.json.
        if (sampling.Series.TryGetValue("database", out var database) && database.Count > 0)
            report.Add(new Metric("database.size", database[^1].Value, "MB", Better.None));

        Console.WriteLine($"  growth over the last {window / 60:0.#} minutes of load{(judged ? "" : ", not judged: the window is shorter than 10 minutes")}:");
        foreach (var (name, unit, trend) in trends.Where(entry => entry.Trend.Grows || entry.Name.StartsWith("memory.", StringComparison.Ordinal) || entry.Name == "database"))
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"    {name,-32} {trend.First,10:0.##} to {trend.Last,10:0.##} {unit}, {trend.PerHour,10:0.##} an hour{(trend.Grows ? "   GROWS" : "")}"));
    }

    private static void Write(string folder, Chaos chaos, Sampling sampling, JsonNode result)
    {
        var faults = chaos.Done.Select(fault => new { fault.Kind, fault.Target, fault.From, fault.To });
        var series = sampling.Series.ToDictionary(entry => entry.Key, entry => entry.Value.Select(sample => new[] { sample.Seconds, sample.Value, sample.Life }));
        var file = Path.Combine(folder, "endurance.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new { faults, result, series }, Indented));
        Console.WriteLine($"  ledger, faults and samples: {file}");
        foreach (var fault in result["accounts"]!["faults"]!.AsArray().Take(10)) Console.WriteLine($"  {fault!.ToJsonString()}");
    }
}
