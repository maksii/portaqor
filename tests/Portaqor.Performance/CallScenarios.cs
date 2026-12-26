using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Portaqor.Performance.Lab;
using Portaqor.TestKit;

namespace Portaqor.Performance;

/// <summary>
/// Page and public calls: time added, throughput, saves, floods, a greedy contact, a slow service, overload, scaling and stress. The defaults are those of a short trial;
/// the command of a run that counts is in the README.
/// </summary>
internal static class CallScenarios
{
    /// <summary>The limit of one contact is not what capacity runs measure.</summary>
    private const string Unlimited = "env.Portaqor__Limits__PerMinute";

    public static IReadOnlyList<Scenario> All { get; } =
    [
        new("calls", "Time added by Portaqor at 500 calls/s with 2 KB messages",
            new Dictionary<string, string> { ["rate"] = "500", ["mix"] = "ping:1,read:1,list:1", ["contacts"] = "2000" }, TimeAddedAsync),
        new("throughput", "2000 signed-in calls/s for one instance with an echo handler",
            new Dictionary<string, string> { ["rate"] = "2000", ["mix"] = "ping:1", ["contacts"] = "5000",
                // "same": one load process that warms up and then measures, so that the window starts with the connections and callers of a
                // steady state; the warm-up is reported apart. "separate": as the other call scenarios, a warm-up of its own.
                ["window"] = "same", ["warmup"] = "60s",
                // Callers of the load generator that exist before the load. A generator that has to make them during a short stall skips calls.
                ["ready"] = "2000",
                // The most callers. With 4,000 of them, grown during the cold start, the calls took seconds on the way while the instance was idle.
                ["most"] = "2000" }, ThroughputAsync),
        new("save", "Calls that save: added time beside one flush of the disk",
            new Dictionary<string, string> { ["rate"] = "200", ["mix"] = "save:1", ["contacts"] = "2000" }, SaveAsync),
        new("flood", "1000 public calls/s from 100 addresses beside 200 signed-in calls/s",
            new Dictionary<string, string> { ["rate"] = "200", ["mix"] = "ping:1,read:1", ["public"] = "1000", ["addresses"] = "100", ["pairs"] = "3", ["duration"] = "40s", ["contacts"] = "1000", ["publicop"] = "lookup",
                // The load generator stands for the trusted proxy that names the addresses.
                ["env.Portaqor__Proxy__None"] = "false", ["env.Portaqor__Proxy__KnownNetworks__0"] = "10.0.0.0/8",
                ["env.Portaqor__Proxy__KnownNetworks__1"] = "172.16.0.0/12", ["env.Portaqor__Proxy__KnownNetworks__2"] = "192.168.0.0/16",
                // The ingress of Azure Container Apps can connect from this range. Without it every visitor has its address.
                ["env.Portaqor__Proxy__KnownNetworks__3"] = "100.64.0.0/10",
            },
            (c, s, r) => BesideAsync(c, s, r, "PUBLIC", s["public"], 1.2)),
        new("greedy", "One contact with 1000 calls/s beside 200 signed-in calls/s",
            new Dictionary<string, string> { ["rate"] = "200", ["mix"] = "ping:1,read:1", ["greedy"] = "1000", ["pairs"] = "3", ["duration"] = "30s", ["contacts"] = "1000" },
            (c, s, r) => BesideAsync(c, s, r, "GREEDY", s["greedy"], 1.2)),
        new("slowservice", "An outside service that answers after 30 s, called at its full limit",
            new Dictionary<string, string> { ["rate"] = "200", ["mix"] = "ping:1,read:1", ["slowrate"] = "20", ["pairs"] = "3", ["duration"] = "40s", ["contacts"] = "1000" },
            SlowServiceAsync),
        new("overload", "Three times the capacity",
            new Dictionary<string, string>
            {
                ["mix"] = "read:1", ["delay"] = "200", ["vus"] = "200", ["contacts"] = "2000", ["duration"] = "40s", [Unlimited] = "1000000",
                // "bare": the same load on a web server without Portaqor, to see what the platform does under it. Only with mix=ping:1.
                ["target"] = "product",
                // Above 0: the overload is this many callers that each send the next call at once, so that so many calls are open the whole time.
                // A new connection above the bound of the instance gets 503 or is closed, so that not every call succeeds. Promised then: the instance
                // lives, no six health checks in a row fail within the time of a probe, and ten seconds after the load it answers as before.
                ["callers"] = "0",
                // "true": a refused caller waits as Retry-After says before the next call, as the browser client does. "false": it sends at once.
                ["patient"] = "true",
                // "recorded", for a load that the processor limits: the times have no promise, because no bound of one process keeps them.
                ["times"] = "promised",
            },
            OverloadAsync),
        new("platform-save", "Two durable writes of PostgreSQL alone, which each call that saves waits for",
            new Dictionary<string, string> { ["rate"] = "200", ["duration"] = "40s" }, PlatformSaveAsync),
        new("scale", "One, two and three instances without Dataverse",
            new Dictionary<string, string> { ["mix"] = "ping:1", ["cpus"] = "0.5", ["vus"] = "600", ["contacts"] = "1000", ["duration"] = "20s", ["payload"] = "256", [Unlimited] = "1000000" },
            ScaleAsync),
        new("stress", "The load grows past the breaking point and drops back",
            new Dictionary<string, string>
            {
                ["mix"] = "ping:2,read:2,save:1", ["normal"] = "300", ["peak"] = "6000", ["contacts"] = "2000", ["before"] = "20s", ["up"] = "40s", ["hold"] = "20s",
                ["after"] = "90s", ["duration"] = "170s", [Unlimited] = "1000000",
            },
            StressAsync),
    ];

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static Dictionary<string, string> Load(Containers containers, Settings settings, string duration) => new()
    {
        ["BASES"] = string.Join(',', containers.Instances),
        ["MIX"] = JsonSerializer.Serialize(settings["mix"].Split(',').Select(part => part.Split(':'))
            .Select(part => new { op = part[0], weight = double.Parse(part[1], CultureInfo.InvariantCulture) })),
        ["PAYLOAD"] = settings["payload"],
        ["DURATION"] = duration,
    };

    private static Task<JsonNode> K6Async(Containers containers, Dictionary<string, string> environment, TimeSpan duration) =>
        containers.K6Async("pages.js", environment, duration + TimeSpan.FromMinutes(3));

    private static double Value(JsonNode metrics, string metric, string value) => Math.Round(metrics[metric]?["values"]?[value]?.GetValue<double>() ?? 0, 3);

    /// <summary>Runs first and is not measured: at a rate, or without one as fast as the instances answer.</summary>
    private static async Task WarmUpAsync(Containers containers, Settings settings, string? rate, string? bases = null)
    {
        if (settings.Time("warmup") <= TimeSpan.Zero) return;
        var load = Load(containers, settings, settings["warmup"]);
        load[rate is null ? "VUS" : "RATE"] = rate ?? settings["vus"];
        if (bases is not null) load["BASES"] = bases;
        await K6Async(containers, load, settings.Time("warmup"));
    }

    /// <summary>One measured load at a fixed rate.</summary>
    private static async Task<JsonNode> AtRateAsync(
        Containers containers, Settings settings, Report report, string rate, string prefix = "", string? bases = null, int callers = 0)
    {
        var load = Load(containers, settings, settings["duration"]);
        load[callers > 0 ? "VUS" : "RATE"] = callers > 0 ? Number(callers) : rate;
        if (prefix is "normal." or "over.") load["OVERLOAD"] = "true";
        if (bases is not null) load["BASES"] = bases;
        if (callers > 0) load["PATIENT"] = settings["patient"];
        JsonNode metrics = null!;
        await containers.MeasureAsync(report, async () => metrics = await K6Async(containers, load, settings.Time("duration")), prefix);
        return metrics;
    }

    private static void Times(Report report, JsonNode metrics, string metric, string name, double? p95 = null, double? p99 = null)
    {
        report.Add(new Metric($"{name}.p50", Value(metrics, metric, "p(50)"), "ms", Better.Lower, Slack: 2));
        report.Add(new Metric($"{name}.p95", Value(metrics, metric, "p(95)"), "ms", Better.Lower, Target: p95, Slack: 3));
        report.Add(new Metric($"{name}.p99", Value(metrics, metric, "p(99)"), "ms", Better.Lower, Target: p99, Slack: 10));
    }

    /// <summary>Calls a second, failed calls and calls that could not be sent.</summary>
    private static void Outcome(Report report, JsonNode metrics, string rate)
    {
        report.Add(new Metric("calls", Value(metrics, "http_reqs", "rate"), "1/s", Better.Higher, Target: 0.99 * double.Parse(rate, CultureInfo.InvariantCulture)));
        report.Add(new Metric("failed", Value(metrics, "refused", "count") + Value(metrics, "errors", "count"), "calls", Better.Lower, Target: 0));
        report.Add(new Metric("dropped", Value(metrics, "dropped_iterations", "count"), "calls", Better.Lower, Target: 0));
    }

    private static async Task TimeAddedAsync(Containers containers, Settings settings, Report report)
    {
        await WarmUpAsync(containers, settings, settings["rate"]);
        var metrics = await AtRateAsync(containers, settings, report, settings["rate"]);
        foreach (var op in settings["mix"].Split(',').Select(part => part.Split(':')[0])) Times(report, metrics, $"op_{op}", op);
        Times(report, metrics, "added", "added", p95: 5, p99: 15);
        Outcome(report, metrics, settings["rate"]);
    }

    private static async Task ThroughputAsync(Containers containers, Settings settings, Report report)
    {
        var warm = settings["window"] == "same" ? settings.Time("warmup").TotalSeconds : 0;
        if (warm <= 0) await WarmUpAsync(containers, settings, settings["rate"]);
        var load = Load(containers, settings, settings["duration"]);
        load["RATE"] = settings["rate"];
        load["VUS_READY"] = settings["ready"];
        load["VUS_MOST"] = settings["most"];
        load["WARM"] = Number(warm);
        JsonNode metrics = null!;
        var stats = await containers.MeasureAsync(report, async () => metrics = await K6Async(containers, load, settings.Time("duration") + TimeSpan.FromSeconds(warm)));
        Times(report, metrics, "ok", "ping");
        if (warm <= 0)
        {
            Outcome(report, metrics, settings["rate"]);
        }
        else
        {
            var rate = double.Parse(settings["rate"], CultureInfo.InvariantCulture);
            var seconds = settings.Time("duration").TotalSeconds;
            ThroughputWindows(report, metrics, rate, warm, seconds);
            // The journal of this run covers both windows. Read counts only, after measurement, without transferring any request details.
            var journal = await containers.SqlAsync("""
                SELECT count(*), count(*) FILTER (WHERE reason = 'Too many requests wait for Dataverse.')
                  FROM portaqor.request_problem WHERE status = 503
                """);
            ThroughputDetails(report, metrics, stats, journal);
        }

        if (!Sampler.On) return;
        // Where the time of a slow call went: in the instance, or before and after it.
        foreach (var (metric, value, name) in new[]
                 {
                     ("added", "p(99)", "server.p99"), ("added", "max", "server.max"), ("ok", "max", "ping.max"),
                     ("http_req_blocked", "p(99)", "blocked.p99"), ("http_req_blocked", "max", "blocked.max"),
                 })
            report.Add(new Metric(name, Value(metrics, metric, value), "ms", Better.None));
        report.Add(new Metric("callers.most", Value(metrics, "vus_max", "value"), "calls", Better.None));
    }

    internal static void ThroughputWindows(Report report, JsonNode metrics, double rate, double warm, double seconds)
    {
        var cold = Value(metrics, "cold", "count");
        var sent = Value(metrics, "measured", "count");
        report.Add(new Metric("calls", Math.Round(sent / seconds, 3), "1/s", Better.Higher, Target: 0.99 * rate));
        report.Add(new Metric("failed", Value(metrics, "refused", "count") + Value(metrics, "errors", "count"), "calls", Better.Lower, Target: 0));
        // What the rate asks for in the window less what was started in it. One call at each end can fall on either side.
        report.Add(new Metric("dropped", Math.Max(0, Math.Round(rate * seconds) - sent - 2), "calls", Better.Lower, Target: 0));
        // How an instance that just started behaves, without a promise.
        report.Add(new Metric("cold.not.sent", Math.Max(0, Math.Round(rate * warm) - cold), "calls", Better.None));
        report.Add(new Metric("cold.failed", Value(metrics, "cold_failed", "count"), "calls", Better.None));
        report.Add(new Metric("cold.p95", Value(metrics, "cold_ok", "p(95)"), "ms", Better.None));
        report.Add(new Metric("cold.max", Value(metrics, "cold_ok", "max"), "ms", Better.None));

        // Starts can fall on the other side of the boundary. Preserve both counts and the generator's totals.
        report.Add(new Metric("cold.expected", Math.Round(rate * warm), "calls", Better.None));
        report.Add(new Metric("cold.started", cold, "calls", Better.None));
        report.Add(new Metric("measured.expected", Math.Round(rate * seconds), "calls", Better.None));
        report.Add(new Metric("measured.started", sent, "calls", Better.None));
        report.Add(new Metric("total.expected", Math.Round(rate * (warm + seconds)), "calls", Better.None));
        report.Add(new Metric("total.started", cold + sent, "calls", Better.None));
        Counter("iterations", "k6.iterations");
        Counter("dropped_iterations", "k6.dropped.iterations");
        Counter("http_reqs", "k6.http.requests");

        void Counter(string key, string name)
        {
            if (metrics[key]?["values"]?["count"] is { } count) report.Add(new Metric(name, count.GetValue<double>(), "calls", Better.None));
        }
    }

    internal static void ThroughputDetails(Report report, JsonNode metrics, JsonNode stats, string journal)
    {
        const string Prefix = "cold_status_";
        foreach (var name in metrics.AsObject().Select(entry => entry.Key).Where(name => name.StartsWith(Prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            if (Value(metrics, name, "count") is > 0 and var count) report.Add(new Metric($"cold.status.{name[Prefix.Length..]}", count, "calls", Better.None));
        report.Add(new Metric("cold.refused.without.pause", Value(metrics, "cold_refused_bare", "count"), "calls", Better.None));

        var problems = journal.Split('|');
        report.Add(new Metric("journal.503", long.Parse(problems[0], CultureInfo.InvariantCulture), "calls", Better.None));
        report.Add(new Metric("journal.503.dataverse.queue.full", long.Parse(problems[1], CultureInfo.InvariantCulture), "calls", Better.None));
        var requests = stats["byRequest"]!.AsObject();
        long Batches(string suffix) => requests.Where(entry => entry.Key.EndsWith(suffix, StringComparison.Ordinal)).Sum(entry => entry.Value!.GetValue<long>());
        report.Add(new Metric("dataverse.one.contact", Batches(" (one contact)"), "requests", Better.None));
        report.Add(new Metric("dataverse.several.contacts", Batches(" (several contacts)"), "requests", Better.None));
    }

    private static async Task SaveAsync(Containers containers, Settings settings, Report report)
    {
        await WarmUpAsync(containers, settings, settings["rate"]);
        var metrics = await AtRateAsync(containers, settings, report, settings["rate"]);
        Times(report, metrics, "ok", "save");
        Times(report, metrics, "added", "added");
        Outcome(report, metrics, settings["rate"]);
        // A save waits for two durable writes: the claim of the request key, and the answer. So its added time is judged in flushes.
        if (containers.Flush is { FdatasyncMs: { } alone, WalFsyncDuringRunMs: var during })
        {
            report.Add(new Metric("added.p50.flushes", Math.Round(Value(metrics, "added", "p(50)") / alone, 2), "flushes alone", Better.None));
            if (during is > 0) report.Add(new Metric("added.p50.flushes.run", Math.Round(Value(metrics, "added", "p(50)") / during.Value, 2), "flushes in the run", Better.None));
        }
    }

    /// <summary>pgbench on the same volume: transactions of one call that saves, two commits of one row each, at the same rate.</summary>
    private static async Task PlatformSaveAsync(Containers containers, Settings settings, Report report)
    {
        await containers.SqlAsync("CREATE TABLE public.f09 (id bigint GENERATED ALWAYS AS IDENTITY, payload text)");
        const string Insert = "INSERT INTO public.f09 (payload) VALUES (repeat(chr(120), 500));";
        var script = $$"""
            cd /tmp && printf '{{Insert}}\n{{Insert}}\n' > f09.sql &&
            pgbench -U postgres -d portaqor -n -f f09.sql -c 32 -j 4 -R {{settings["rate"]}} -T {{Number(settings.Time("duration").TotalSeconds)}} -l --log-prefix=f09 > /dev/null &&
            cat f09.[0-9]* | sort -n -k3,3 | awk '{ a[NR] = $3 } END { print a[int(NR * 0.5)], a[int(NR * 0.95)], a[int(NR * 0.99)], NR }'
            """.ReplaceLineEndings("\n");
        string[] values = [];
        await containers.MeasureAsync(report, async () => values = (await containers.ExecAsync("postgres", "sh", "-c", script)).Trim().Split(' '));
        double Milliseconds(int i) => Math.Round(double.Parse(values[i], CultureInfo.InvariantCulture) / 1000, 3);
        report.Add(new Metric("commits.p50", Milliseconds(0), "ms", Better.Lower, Slack: 2));
        report.Add(new Metric("commits.p95", Milliseconds(1), "ms", Better.Lower, Slack: 5));
        report.Add(new Metric("commits.p99", Milliseconds(2), "ms", Better.Lower, Slack: 10));
        report.Add(new Metric("commits.transactions", double.Parse(values[3], CultureInfo.InvariantCulture), "calls", Better.None));
        if (containers.Flush is { FdatasyncMs: { } alone, WalFsyncDuringRunMs: var during })
        {
            report.Add(new Metric("commits.p50.flushes", Math.Round(Milliseconds(0) / alone, 2), "flushes alone", Better.None));
            if (during is > 0) report.Add(new Metric("commits.p50.flushes.run", Math.Round(Milliseconds(0) / during.Value, 2), "flushes in the run", Better.None));
        }
    }

    /// <summary>The signed-in load alone and beside another load, in turn. The medians of the p95 are compared.</summary>
    private static async Task BesideAsync(Containers containers, Settings settings, Report report, string kind, string rate, double limit)
    {
        await WarmUpAsync(containers, settings, settings["rate"]);
        var (alone, beside) = (new List<double>(), new List<double>());
        JsonNode last = null!;
        for (var pair = 1; pair <= settings.Number("pairs"); pair++)
        {
            foreach (var isBeside in new[] { false, true })
            {
                var load = Load(containers, settings, settings["duration"]);
                load["RATE"] = settings["rate"];
                load["ADDRESSES"] = settings.All.GetValueOrDefault("addresses", "100");
                if (isBeside) load[$"{kind}_RATE"] = rate;
                if (settings.All.TryGetValue("publicop", out var operation)) load["PUBLIC_OP"] = operation;
                JsonNode metrics = null!;
                await containers.MeasureAsync(report, async () => metrics = await K6Async(containers, load, settings.Time("duration")), $"{(isBeside ? "beside" : "alone")}{pair}.");
                (isBeside ? beside : alone).Add(Value(metrics, "ok", "p(95)"));
                // The part of the time of the signed-in calls that the instance spent itself, and not waiting for Dataverse.
                if (Sampler.On)
                {
                    foreach (var percentile in new[] { "p(50)", "p(95)" })
                        report.Add(new Metric($"{(isBeside ? "beside" : "alone")}{pair}.added.{percentile}", Value(metrics, "added", percentile), "ms", Better.None));
                }
                report.Add(new Metric($"{(isBeside ? "beside" : "alone")}{pair}.signed.p95", Value(metrics, "ok", "p(95)"), "ms", Better.None));
                report.Add(new Metric($"{(isBeside ? "beside" : "alone")}{pair}.failed", Value(metrics, "refused", "count") + Value(metrics, "errors", "count"), "calls", Better.Lower, Target: 0));
                if (isBeside) last = metrics;
            }
        }

        report.Add(new Metric("signed.alone.p95", Median(alone), "ms", Better.Lower, Slack: 3));
        report.Add(new Metric("signed.beside.p95", Median(beside), "ms", Better.Lower, Slack: 3));
        report.Add(new Metric("signed.ratio", Math.Round(Median(beside) / Median(alone), 3), "times", Better.Lower, Target: limit, Slack: 0.1));
        var other = kind.ToLowerInvariant();
        report.Add(new Metric($"{other}.ok", Value(last, $"{other}_ok", "count"), "calls", Better.None));
        report.Add(new Metric($"{other}.ok.p95", Value(last, $"{other}_ok", "p(95)"), "ms", Better.None));
        report.Add(new Metric($"{other}.refused", Value(last, $"{other}_refused", "count"), "calls", Better.None));
        report.Add(new Metric($"{other}.errors", Value(last, $"{other}_errors", "count"), "calls", Better.Lower, Target: 0));
    }

    private static double Median(List<double> values)
    {
        var ordered = values.Order().ToList();
        return ordered.Count % 2 == 1 ? ordered[ordered.Count / 2] : (ordered[(ordered.Count / 2) - 1] + ordered[ordered.Count / 2]) / 2;
    }

    private static async Task SlowServiceAsync(Containers containers, Settings settings, Report report)
    {
        await containers.StartRoleAsync("slow");
        await WarmUpAsync(containers, settings, settings["rate"]);
        var (alone, beside) = (new List<double>(), new List<double>());
        JsonNode last = null!;
        // The slow calls start first, so that all places of the service are taken when the measured calls begin.
        var lead = TimeSpan.FromSeconds(31);
        var whole = settings.Time("duration") + lead;
        for (var pair = 1; pair <= settings.Number("pairs"); pair++)
        {
            foreach (var isBeside in new[] { false, true })
            {
                var load = Load(containers, settings, settings["duration"]);
                load["RATE"] = settings["rate"];
                load["START"] = $"{Number(lead.TotalSeconds)}s";
                load["SLOW_DURATION"] = $"{Number(whole.TotalSeconds)}s";
                if (isBeside) load["SLOW_RATE"] = settings["slowrate"];
                JsonNode metrics = null!;
                await containers.MeasureAsync(report, async () => metrics = await K6Async(containers, load, whole + lead), $"{(isBeside ? "beside" : "alone")}{pair}.");
                (isBeside ? beside : alone).Add(Value(metrics, "ok", "p(95)"));
                report.Add(new Metric($"{(isBeside ? "beside" : "alone")}{pair}.signed.p95", Value(metrics, "ok", "p(95)"), "ms", Better.None));
                report.Add(new Metric($"{(isBeside ? "beside" : "alone")}{pair}.failed", Value(metrics, "refused", "count") + Value(metrics, "errors", "count"), "calls", Better.Lower, Target: 0));
                if (isBeside) last = metrics;
            }
        }

        report.Add(new Metric("signed.alone.p95", Median(alone), "ms", Better.Lower, Slack: 3));
        report.Add(new Metric("signed.beside.p95", Median(beside), "ms", Better.Lower, Slack: 3));
        report.Add(new Metric("signed.ratio", Math.Round(Median(beside) / Median(alone), 3), "times", Better.Lower, Target: 1.1, Slack: 0.05));
        // 16 is the limit of parallel calls of one service: those are answered after 30 s, all further ones are refused at once.
        report.Add(new Metric("price.ok", Value(last, "price_ok", "count"), "calls", Better.None));
        report.Add(new Metric("price.refused", Value(last, "price_refused", "count"), "calls", Better.None));
        report.Add(new Metric("price.errors", Value(last, "price_errors", "count"), "calls", Better.Lower, Target: 0));
        report.Add(new Metric("price.refused.p95", Value(last, "price_refused", "p(95)"), "ms", Better.Lower, Target: 100, Slack: 20));
    }

    /// <summary>The most that the instances answer: a fixed number of callers that each send the next call at once.</summary>
    private static async Task<double> CapacityAsync(Containers containers, Settings settings, string bases, TimeSpan duration)
    {
        var load = Load(containers, settings, $"{Number(duration.TotalSeconds)}s");
        load["BASES"] = bases;
        load["VUS"] = settings["vus"];
        var metrics = await K6Async(containers, load, duration);
        return Math.Round(Value(metrics, "ok", "count") / duration.TotalSeconds, 1);
    }

    internal static (string Normal, string Over) OverloadRates(Settings settings, double measured)
    {
        var capacity = settings.ProductCapacity ?? measured;
        return (Number(Math.Floor(capacity * 0.7)), Number(Math.Floor(capacity * 3)));
    }

    private static async Task OverloadAsync(Containers containers, Settings settings, Report report)
    {
        string? bases = null;
        if (settings["target"] == "bare")
        {
            bases = await containers.StartRoleAsync("bare");
        }

        // At full load: the capacity is that of compiled code. On a part of a core that takes most of a minute, and a capacity measured
        // before is a third of the real one, so that "three times" would be no overload at all.
        await WarmUpAsync(containers, settings, rate: null, bases);
        double capacity = 0;
        await containers.MeasureAsync(report, async () => capacity = await CapacityAsync(containers, settings, bases ?? string.Join(',', containers.Instances), TimeSpan.FromSeconds(20)), "capacity.");
        report.Add(new Metric("capacity", capacity, "1/s", Better.Higher));
        var (normal, over) = OverloadRates(settings, capacity);
        var before = await AtRateAsync(containers, settings, report, normal, "normal.", bases);
        var callers = settings.Number("callers");
        var isTimePromised = settings["times"] == "promised";
        using var stop = new CancellationTokenSource();
        var probes = callers > 0 && bases is null ? ProbeAsync(containers.Published[0], stop.Token) : null;
        var after = await AtRateAsync(containers, settings, report, over, "over.", bases, callers);
        await stop.CancelAsync();
        // A container that ran out of memory has ended and is not started again here.
        report.Add(new Metric("over.alive", await containers.IsRunningAsync(bases is null ? "host-1" : "bare") ? 1 : 0, "instances", Better.Higher, Target: 1));
        OverloadPhase(report, before, "normal", fixedCallers: false);
        OverloadPhase(report, after, "over", fixedCallers: callers > 0);

        if (probes is not null)
        {
            var (times, failed, inARow) = await probes;
            report.Add(new Metric("probes", times.Count, "probes", Better.None));
            report.Add(new Metric("probes.failed", failed, "probes", Better.None));
            // The templates restart an instance only after six failures in a row.
            report.Add(new Metric("probes.failed.in.a.row", inARow, "probes", Better.Lower, Target: 5));
            report.Add(new Metric("probes.max", Math.Round(times.DefaultIfEmpty().Max()), "ms", Better.Lower, Slack: 500));
            await Task.Delay(TimeSpan.FromSeconds(10));
            var later = await AtRateAsync(containers, settings, report, normal, "later.", bases);
            report.Add(new Metric("later.accepted.p95", Value(later, "ok", "p(95)"), "ms", Better.Lower, Slack: 20));
            report.Add(new Metric("later.failed", Value(later, "refused", "count") + Value(later, "errors", "count"), "calls", Better.Lower, Target: 0));
        }

        report.Add(new Metric("over.refused.p95", Value(after, "refused", "p(95)"), "ms", Better.Lower, Target: isTimePromised ? 100 : null, Slack: 20));
        // "Keep their p95": at most the margin of the lab above the p95 below capacity.
        report.Add(new Metric("accepted.ratio", Math.Round(Value(after, "ok", "p(95)") / Math.Max(1, Value(before, "ok", "p(95)")), 3), "times", Better.Lower, Target: isTimePromised ? 1.2 : null, Slack: 0.1));
    }

    internal static void OverloadPhase(Report report, JsonNode metrics, string name, bool fixedCallers)
    {
        report.Add(new Metric($"{name}.accepted", Value(metrics, "ok", "count"), "calls", Better.None));
        report.Add(new Metric($"{name}.accepted.p95", Value(metrics, "ok", "p(95)"), "ms", Better.Lower, Slack: 20));
        report.Add(new Metric($"{name}.refused", Value(metrics, "refused", "count"), "calls", Better.None));
        report.Add(new Metric($"{name}.errors", Value(metrics, "errors", "count"), "calls", Better.Lower, Target: fixedCallers ? null : 0));
        report.Add(new Metric($"{name}.not.sent", Value(metrics, "dropped_iterations", "count"), "calls", Better.None));
        // The fixed-caller overload allows closed connections but requires a Retry-After on every refusal.
        report.Add(new Metric($"{name}.closed", Value(metrics, "status_0", "count"), "calls", Better.None));
        report.Add(new Metric($"{name}.refused.without.pause", Value(metrics, "refused_bare", "count"), "calls",
            fixedCallers ? Better.Lower : Better.None, Target: fixedCallers ? 0 : null));

        foreach (var key in metrics.AsObject().Select(entry => entry.Key).Order(StringComparer.Ordinal))
        {
            var detail = key switch
            {
                "status_0" => null, // Already counted in closed.
                "status_429" or "status_503" => $"refused.{key["status_".Length..]}",
                _ when key.StartsWith("status_", StringComparison.Ordinal) => $"errors.{key["status_".Length..]}",
                _ when key.StartsWith("transport_", StringComparison.Ordinal) => $"transport.{key["transport_".Length..]}",
                _ => null,
            };
            if (detail is not null && Value(metrics, key, "count") is > 0 and var count) report.Add(new Metric($"{name}.{detail}", count, "calls", Better.None));
        }

        report.Add(new Metric($"{name}.iterations", Value(metrics, "iterations", "count"), "iterations", Better.None));
        report.Add(new Metric($"{name}.http.requests", Value(metrics, "http_reqs", "count"), "requests", Better.None));
        report.Add(new Metric($"{name}.callers.peak", Value(metrics, "vus", "max"), "callers", Better.None));
        report.Add(new Metric($"{name}.callers.max", Value(metrics, "vus_max", "max"), "callers", Better.None));
        foreach (var part in new[] { "blocked", "connecting", "waiting" })
            report.Add(new Metric($"{name}.{part}.p95", Value(metrics, $"http_req_{part}", "p(95)"), "ms", Better.None));
    }

    /// <summary>Asks both health checks every five seconds, each on a new connection and with the time limit of the probes of the templates.</summary>
    private static async Task<(List<double> Times, int Failed, int InARow)> ProbeAsync(Uri host, CancellationToken stop)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, PooledConnectionLifetime = TimeSpan.Zero }) { Timeout = TimeSpan.FromSeconds(10) };
        var (times, failed, longest) = (new List<double>(), 0, 0);
        var inARow = new Dictionary<string, int>();
        while (!stop.IsCancellationRequested)
        {
            foreach (var path in (string[])["/health/live", "/health/ready"])
            {
                var since = System.Diagnostics.Stopwatch.GetTimestamp();
                var before = failed;
                try
                {
                    using var response = await client.GetAsync(new Uri(host, path), CancellationToken.None);
                    if (!response.IsSuccessStatusCode) failed++;
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
                {
                    failed++;
                    Console.WriteLine($"   probe {path} failed: {exception.GetType().Name} {exception.InnerException?.GetType().Name}");
                }

                times.Add(System.Diagnostics.Stopwatch.GetElapsedTime(since).TotalMilliseconds);
                inARow[path] = failed > before ? inARow.GetValueOrDefault(path) + 1 : 0;
                longest = Math.Max(longest, inARow[path]);
            }

            await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(5), stop));
        }

        return (times, failed, longest);
    }

    private static async Task ScaleAsync(Containers containers, Settings settings, Report report)
    {
        // Enough callers that every one of three instances always has work. With 150, sent to one of them at random, the callers gathered
        // at whichever instance waited for its share of the processor, and the other two stood idle.
        var bases = new List<string>(containers.Instances);
        var results = new List<double>();
        for (var count = 1; count <= 3; count++)
        {
            if (count > 1) bases.Add(await containers.AddInstanceAsync());
            var joined = string.Join(',', bases);
            // New instances start cold.
            await CapacityAsync(containers, settings, joined, TimeSpan.FromSeconds(10));
            double capacity = 0;
            await containers.MeasureAsync(report, async () => capacity = await CapacityAsync(containers, settings, joined, settings.Time("duration")), $"instances{count}.");
            results.Add(capacity);
            report.Add(new Metric($"instances{count}.calls", capacity, "1/s", Better.Higher));
        }

        report.Add(new Metric("scale.2", Math.Round(results[1] / results[0], 2), "times", Better.Higher, Target: 1.8, Slack: 0.1));
        report.Add(new Metric("scale.3", Math.Round(results[2] / results[0], 2), "times", Better.Higher, Target: 2.6, Slack: 0.1));
    }

    private static async Task StressAsync(Containers containers, Settings settings, Report report)
    {
        const int Bin = 5;
        var (normal, peak) = (settings.Number("normal"), settings.Number("peak"));
        int Seconds(string name) => (int)settings.Time(name).TotalSeconds;
        var (before, up, hold, after) = (Seconds("before"), Seconds("up"), Seconds("hold"), Seconds("after"));
        await WarmUpAsync(containers, settings, Number(normal));
        var load = Load(containers, settings, settings["duration"]);
        // The last step drops back at once.
        load["STAGES"] = JsonSerializer.Serialize(new[] { new[] { normal, before }, [peak, up], [peak, hold], [normal, 1], [normal, after - 1] });
        load["BIN"] = Number(Bin);
        JsonNode metrics = null!;
        var total = TimeSpan.FromSeconds(before + up + hold + after);
        await containers.MeasureAsync(report, async () => metrics = await K6Async(containers, load, total));

        var slices = Enumerable.Range(0, (int)total.TotalSeconds / Bin)
            .Select(i => (At: i * Bin, Ok: Value(metrics, $"bin_ok_{i}", "count"), P95: Value(metrics, $"bin_ok_{i}", "p(95)"), Bad: Value(metrics, $"bin_bad_{i}", "count")))
            .ToList();
        foreach (var slice in slices)
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {slice.At,4} s  {slice.Ok / Bin,8:0} ok/s  {slice.Bad / Bin,8:0} bad/s  p95 {slice.P95,8:0.#} ms"));
        var quiet = Median([.. slices.Where(s => s.At >= Bin && s.At + Bin <= before).Select(s => s.P95)]);
        var target = Math.Max(quiet * 1.5, quiet + 5);
        // The breaking point: the first slice in which calls failed or took ten times as long.
        var broken = slices.FirstOrDefault(s => s.At >= before && s.At < before + up + hold && (s.Bad > s.Ok * 0.01 || s.P95 > quiet * 10));
        var rateAtBreak = broken == default ? 0 : normal + ((peak - normal) * Math.Clamp((broken.At + (Bin / 2.0) - before) / up, 0, 1));
        var drop = before + up + hold;
        var recovered = slices.Where(s => s.At >= drop).FirstOrDefault(s => slices.Where(later => later.At >= s.At).All(later => later.Bad == 0 && later.P95 <= target));
        var recovery = recovered == default ? total.TotalSeconds - drop : recovered.At + Bin - drop;
        report.Add(new Metric("quiet.p95", quiet, "ms", Better.Lower, Slack: 3));
        report.Add(new Metric("breaking.rate", Math.Round(rateAtBreak), "1/s", Better.None));
        report.Add(new Metric("best.ok", slices.Max(s => s.Ok) / Bin, "1/s", Better.Higher));
        report.Add(new Metric("refused", Value(metrics, "refused", "count"), "calls", Better.None));
        report.Add(new Metric("errors", Value(metrics, "errors", "count"), "calls", Better.None));
        // By answer, so that a conflict of two saves of one row is not taken for a fault. 0: no answer within 30 s.
        foreach (var status in new[] { 0, 400, 401, 403, 409, 500, 502, 504 })
            if (Value(metrics, $"status_{status}", "count") is > 0 and var count) report.Add(new Metric($"errors.{status}", count, "calls", Better.None));
        report.Add(new Metric("recovery", recovery, "s", Better.Lower, Target: 60, Slack: Bin));
        // Nothing is lost: every save that was answered with success reached Dataverse.
        var written = ((await containers.DataverseAsync(HttpMethod.Get, "stats"))!["byTable"] as JsonObject)!
            .Where(entry => entry.Key.StartsWith("PATCH ", StringComparison.Ordinal)).Sum(entry => entry.Value!.GetValue<long>());
        report.Add(new Metric("saves.lost", Math.Max(0, Value(metrics, "saved", "count") - written), "calls", Better.Lower, Target: 0));
    }
}
