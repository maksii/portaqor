using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Portaqor.Performance.Lab;
using Portaqor.Performance.Roles;
using Portaqor.TestKit;

namespace Portaqor.Performance;

/// <summary>
/// Jobs and bulk work. What happens in the database is read from the database of the run: a trigger of the lab notes every new job, and the job
/// <c>tick</c> notes when its handler started, both by the clock of PostgreSQL.
/// </summary>
internal static class JobScenarios
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private static readonly Dictionary<string, string> Recording = new()
    {
        ["env.Perf__RecordStarts"] = "true",
        ["pg.track_commit_timestamp"] = "on",
        ["pg.shared_preload_libraries"] = "pg_stat_statements",
    };

    /// <summary>One instance that answers pages and one that runs jobs, so a new job is heard of only over PostgreSQL.</summary>
    private static readonly Dictionary<string, string> TwoRoles = new(Recording)
    {
        ["instances"] = "2",
        ["env.host-1:Portaqor__Workers__Roles__0"] = "Api",
        ["env.host-2:Portaqor__Workers__Roles__0"] = "Worker",
        ["rate"] = "20",
        ["duration"] = "50s",
        ["warmup"] = "10s",
    };

    /// <summary>Every retention of ten minutes: otherwise the audit of 180 days grows for the whole run.</summary>
    private static readonly Dictionary<string, string> ShortRetention = new[]
    {
        "Audit", "Jobs", "Problems", "Deliveries", "EventKeys", "RequestKeys", "StreamEvents", "VisitorJobKeys",
    }.ToDictionary(name => $"env.Portaqor__Retention__{name}", _ => "00:10:00");

    public static readonly IReadOnlyList<Scenario> All =
    [
        new("jobstart", "From the commit of a new job to the start of its handler, with a free worker", TwoRoles, StartAsync(100)),
        new("jobstart-nolisten", "The same when the worker hears of nothing and asks",
            new Dictionary<string, string>(TwoRoles) { ["env.host-2:Perf__NoListener"] = "true" }, StartAsync(1200)),
        new("jobrate", "Small jobs at a fixed rate with a retention of ten minutes: queue and size of the database",
            new Dictionary<string, string>(ShortRetention) { ["rate"] = "100", ["duration"] = "2m", ["warmup"] = "0s", ["sample"] = "10s", ["pg.shared_preload_libraries"] = "pg_stat_statements" },
            RateAsync),
        new("bulk", "A bulk job against a minimal loader at the same parallelism",
            new Dictionary<string, string>
            {
                ["delay"] = "100", ["items"] = "20", ["payload"] = "200", ["rows"] = "600000", ["warmrows"] = "20000", ["pairs"] = "2",
                ["pg.shared_preload_libraries"] = "pg_stat_statements",
            },
            BulkAsync),
        new("bulk-pages", "Page calls alone, beside a bulk job, and beside the minimal loader doing the same work",
            new Dictionary<string, string> { ["delay"] = "100", ["items"] = "20", ["payload"] = "200", ["rate"] = "100", ["duration"] = "30s", ["warmup"] = "15s", ["pairs"] = "2" },
            BulkPagesAsync),
        new("fairness", "Start of a job of one portal while ten thousand jobs of another one wait",
            new Dictionary<string, string>(Recording)
            {
                ["sites"] = "2", ["contacts"] = "520", ["env.Portaqor__Limits__PerMinute"] = "1000", ["waiting"] = "10000", ["jobms"] = "1000", ["probes"] = "20",
            }, FairnessAsync),
        new("jobstress", "Job starts beyond what the instance can do, and back",
            new Dictionary<string, string>(Recording)
            {
                ["rate"] = "100", ["peak"] = "1500", ["base"] = "40s", ["ramp"] = "20s", ["hold"] = "40s", ["back"] = "100s",
                ["env.Portaqor__Limits__PerMinute"] = "100000",
            }, StressAsync),
    ];

    // ------------------------------------------------------------------------------------------------ Start of jobs

    private static Func<Containers, Settings, Report, Task> StartAsync(double promise) => async (containers, settings, report) =>
    {
        await PrepareAsync(containers);
        Dictionary<string, string> Load(string duration) => Jobs(containers, 0, new Stage(Settings.Duration(duration).TotalSeconds, settings.Number("rate")));
        if (settings.Time("warmup") > TimeSpan.Zero)
        {
            await containers.K6Async("jobs.js", Load(settings["warmup"]), settings.Time("warmup") + TimeSpan.FromMinutes(2));
            await DrainAsync(containers, TimeSpan.FromMinutes(1));
            await containers.SqlAsync("TRUNCATE perf.created, perf.started");
        }

        JsonNode k6 = null!;
        await containers.MeasureAsync(report, async () =>
        {
            k6 = await containers.K6Async("jobs.js", Load(settings["duration"]), settings.Time("duration") + TimeSpan.FromMinutes(2));
            await DrainAsync(containers, TimeSpan.FromMinutes(1));
        });

        var values = (await containers.SqlAsync($"""
            SELECT count(s.job_id), count(*) - count(s.job_id),
                   percentile_cont(0.5) WITHIN GROUP (ORDER BY {Latency}), percentile_cont(0.95) WITHIN GROUP (ORDER BY {Latency}),
                   percentile_cont(0.99) WITHIN GROUP (ORDER BY {Latency}), max({Latency})
              FROM perf.created c LEFT JOIN perf.started s USING (job_id)
            """)).Split('|').Select(Number).ToArray();
        report.Add(new Metric("jobstart.jobs", values[0], "jobs", Better.Higher, Target: Math.Floor(0.99 * settings.Number("rate") * settings.Time("duration").TotalSeconds)));
        report.Add(new Metric("jobstart.never", values[1], "jobs", Better.Lower, Target: 0));
        report.Add(new Metric("jobstart.p50", values[2], "ms", Better.Lower, Slack: 10));
        report.Add(new Metric("jobstart.p95", values[3], "ms", Better.Lower, Target: promise, Slack: 20));
        report.Add(new Metric("jobstart.p99", values[4], "ms", Better.Lower, Slack: 50));
        report.Add(new Metric("jobstart.max", values[5], "ms", Better.None));
        report.Add(new Metric("start.call.p95", Value(k6, "start_call", "p(95)"), "ms", Better.Lower, Slack: 10));
        await DiagnosticsAsync(containers);
    };

    // ------------------------------------------------------------------------------------------------ Job rate and database size

    private static async Task RateAsync(Containers containers, Settings settings, Report report)
    {
        var rate = settings.Number("rate");
        var duration = settings.Time("duration");
        var every = settings.Time("sample");
        if (every > TimeSpan.FromMinutes(5)) throw new ArgumentException("sample is at most 5m, so that the minutes 25 to 30 have one.");
        var samples = new List<Sample>();
        var file = Path.Combine(containers.Folder, "samples.json");
        JsonNode k6 = null!;
        await containers.MeasureAsync(report, async () =>
        {
            var load = containers.K6Async("jobs.js", Jobs(containers, 0, new Stage(duration.TotalSeconds, rate)), duration + TimeSpan.FromMinutes(3));
            var clock = Stopwatch.StartNew();
            for (var due = every; due <= duration; due += every)
            {
                var wait = due - clock.Elapsed;
                // Ends early when the load fails.
                if (wait > TimeSpan.Zero) await ((Task)load).WaitAsync(wait).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (load.IsFaulted) break;
                samples.Add(await SampleAsync(containers, clock.Elapsed));
                // Written each time, so a run that dies still leaves what it saw.
                await File.WriteAllTextAsync(file, JsonSerializer.Serialize(samples, JsonSerializerOptions.Web));
            }

            k6 = await load;
        });
        await DrainAsync(containers, TimeSpan.FromMinutes(3));

        // The first sample is left out: the rate has just started.
        var steady = samples.Skip(1).ToList();
        var tenth = Math.Max(1, steady.Count / 10);
        var first = steady.Take(tenth).Average(sample => sample.Queued);
        var last = steady.TakeLast(tenth).Average(sample => sample.Queued);
        report.Add(new Metric("jobs.accepted", Value(k6, "accepted", "count"), "jobs", Better.Higher, Target: Math.Floor(0.99 * rate * duration.TotalSeconds)));
        report.Add(new Metric("queue.start", Math.Round(first, 1), "jobs", Better.None));
        report.Add(new Metric("queue.end", Math.Round(last, 1), "jobs", Better.None));
        // A job that only waits for one of the 8 slots at this instant is not a growing queue.
        report.Add(new Metric("queue.growth", Math.Round(last - first, 1), "jobs", Better.Lower, Target: 8, Slack: 8));
        report.Add(new Metric("queue.max", samples.Max(sample => sample.Queued), "jobs", Better.None));
        report.Add(new Metric("jobs.unfinished", await NumberAsync(containers, "SELECT count(*) FROM portaqor.job WHERE finished_at IS NULL"), "jobs", Better.Lower, Target: 0));
        report.Add(new Metric("db.size.end", Math.Round(samples[^1].DatabaseMb, 1), "MB", Better.Lower, Slack: 20));
        var half = samples.Last(sample => sample.Seconds <= duration.TotalSeconds / 2 + 1);
        report.Add(new Metric("db.growth.secondhalf", Math.Round(samples[^1].DatabaseMb - half.DatabaseMb, 1), "MB", Better.None));
        if (duration > TimeSpan.FromMinutes(35))
            report.Add(new Metric("db.growth.after30", GrowthAfterHalfAnHour(samples.Select(sample => (sample.Seconds, sample.DatabaseMb))), "%", Better.Lower, Target: 2, Slack: 2));

        await DiagnosticsAsync(containers);
    }

    /// <summary>
    /// "Stops growing after 30 minutes": how many percent the largest size afterwards is above the largest size of the minutes 25 to 30.
    /// </summary>
    internal static double GrowthAfterHalfAnHour(IEnumerable<(double Seconds, double Mb)> samples)
    {
        var all = samples.ToList();
        var before = all.Where(sample => sample.Seconds is > 25 * 60 and <= (30 * 60) + 1).Max(sample => sample.Mb);
        var after = all.Where(sample => sample.Seconds > 30 * 60).Max(sample => sample.Mb);
        return Math.Round(100 * (after - before) / before, 2);
    }

    private static async Task<Sample> SampleAsync(Containers containers, TimeSpan at)
    {
        var values = (await containers.SqlAsync("""
            SELECT (SELECT count(*) FROM portaqor.job WHERE state = 'queued'), (SELECT count(*) FROM portaqor.job WHERE state = 'running'),
                   (SELECT count(*) FROM portaqor.job), pg_database_size(current_database()) / 1048576.0,
                   pg_total_relation_size('portaqor.job') / 1048576.0, pg_total_relation_size('portaqor.job_timeline') / 1048576.0,
                   pg_total_relation_size('portaqor.event') / 1048576.0, pg_total_relation_size('portaqor.request_key') / 1048576.0,
                   pg_total_relation_size('portaqor.audit_entry') / 1048576.0,
                   (SELECT coalesce(sum(n_dead_tup), 0) FROM pg_stat_user_tables WHERE schemaname = 'portaqor')
            """)).Split('|').Select(Number).ToArray();
        return new Sample(Math.Round(at.TotalSeconds), values[0], values[1], values[2], values[3], values[4], values[5], values[6], values[7], values[8], values[9]);
    }

    private sealed record Sample(
        double Seconds, double Queued, double Running, double Jobs, double DatabaseMb, double JobMb, double TimelineMb, double EventMb, double RequestKeyMb,
        double AuditMb, double DeadRows);

    // ------------------------------------------------------------------------------------------------ Bulk writes

    private static async Task BulkAsync(Containers containers, Settings settings, Report report)
    {
        var rows = settings.Number("rows");
        var dop = settings.Number("dop");
        // Portaqor sends the 400 rows of one call as four messages at once.
        var calls = Math.Max(1, dop / 4);
        using var client = Client(containers);
        var contact = Contact.Read(Path.Combine(containers.Folder, "load", "contacts.json"))[0];
        BulkInput Input(int count, int parallel) => new(count, 0, parallel, settings.Number("contacts"), settings.Number("items"), settings.Number("payload"));

        async Task<(double Rate, double Failed)> JobAsync(int count, int parallel)
        {
            var job = await PostJobAsync(client, contact, World.Site, World.Origin, "bulk", Input(count, parallel));
            await DrainAsync(containers, TimeSpan.FromMinutes(5));
            var values = (await containers.SqlAsync($"""
                SELECT (result->>'written')::bigint / extract(epoch FROM finished_at - started_at), (result->>'failed')::bigint, state
                  FROM portaqor.job WHERE id = '{job}'
                """)).Split('|');
            return values[2] == "succeeded" ? (Number(values[0]), Number(values[1])) : throw new InvalidOperationException($"The bulk job ended as {values[2]}.");
        }

        async Task<double> LoaderAsync(int count, int parallel)
        {
            var result = await containers.GenerateAsync("loader",
                [
                    $"url={Containers.DataverseAddress}", $"rows={count}", $"parallel={parallel}", $"contacts={settings["contacts"]}", $"items={settings["items"]}",
                    $"payload={settings["payload"]}",
                ], TimeSpan.FromMinutes(6), limited: true);
            return result["rows"]!.GetValue<double>() / result["seconds"]!.GetValue<double>();
        }

        var warm = settings.Number("warmrows");
        if (warm > 0)
        {
            await LoaderAsync(warm, dop);
            await JobAsync(warm, calls);
        }

        var loader = new List<double>();
        var job = new List<double>();
        var failed = 0d;
        double defaultJob = 0, defaultLoader = 0;
        await containers.MeasureAsync(report, async () =>
        {
            for (var pair = 0; pair < settings.Number("pairs"); pair++)
            {
                loader.Add(await LoaderAsync(rows, dop));
                var (rate, wrong) = await JobAsync(rows, calls);
                job.Add(rate);
                failed += wrong;
            }

            // What a handler gets that writes with one call after the other: four messages at once.
            (defaultJob, var more) = await JobAsync(rows / 4, 1);
            failed += more;
            defaultLoader = await LoaderAsync(rows / 4, 4);
        });

        for (var pair = 0; pair < job.Count; pair++)
            Console.WriteLine(string.Create(Invariant, $"  pair {pair + 1}: loader {loader[pair]:0} rows/s, job {job[pair]:0} rows/s, {100 * job[pair] / loader[pair]:0.0} %"));
        report.Add(new Metric("bulk.loader", Math.Round(loader.Average()), "rows/s", Better.None));
        report.Add(new Metric("bulk.job", Math.Round(job.Average()), "rows/s", Better.Higher));
        report.Add(new Metric("bulk.ratio", Math.Round(100 * job.Average() / loader.Average(), 1), "%", Better.Higher, Target: 90));
        report.Add(new Metric("bulk.ratio.onecall", Math.Round(100 * defaultJob / defaultLoader, 1), "%", Better.Higher, Target: 90));
        report.Add(new Metric("bulk.failed", failed, "rows", Better.Lower, Target: 0));
        await DiagnosticsAsync(containers);
    }

    private static async Task BulkPagesAsync(Containers containers, Settings settings, Report report)
    {
        var duration = settings.Time("duration");
        var calls = Math.Max(1, settings.Number("dop") / 4);
        using var client = Client(containers);
        var contact = Contact.Read(Path.Combine(containers.Folder, "load", "contacts.json"))[0];
        Dictionary<string, string> Load(TimeSpan time) => new()
        {
            ["BASES"] = containers.Instances[0], ["MIX"] = """[{"op":"read","weight":1}]""", ["PAYLOAD"] = settings["payload"],
            ["RATE"] = settings["rate"], ["DURATION"] = $"{time.TotalSeconds.ToString(Invariant)}s",
        };
        BulkInput Bulk(int seconds) => new(0, seconds, calls, settings.Number("contacts"), settings.Number("items"), settings.Number("payload"));
        Task<JsonNode> CallsAsync(TimeSpan time) => containers.K6Async("calls.js", Load(time), time + TimeSpan.FromMinutes(2));

        if (settings.Time("warmup") > TimeSpan.Zero) await CallsAsync(settings.Time("warmup"));
        var alone = new List<(double P95, double Added)>();
        var beside = new List<(double P95, double Added)>();
        var rates = new List<double>();
        // The control: the same updates without Portaqor. What slows pages down then is the fake Dataverse or the machine.
        var control = new List<double>();
        double failed = 0;
        await containers.MeasureAsync(report, async () =>
        {
            for (var pair = 0; pair < settings.Number("pairs"); pair++)
            {
                var k6 = await CallsAsync(duration);
                alone.Add((Value(k6, "op_read", "p(95)"), Value(k6, "added", "p(95)")));
                failed += Value(k6, "failed_calls", "passes");

                // Long enough to cover the calls, also while k6 starts and ends.
                var job = await PostJobAsync(client, contact, World.Site, World.Origin, "bulk", Bulk((int)duration.TotalSeconds + 15));
                await UntilAsync(containers, $"SELECT count(*) FROM portaqor.job WHERE id = '{job}' AND state = 'running'", 1, TimeSpan.FromSeconds(30));
                await Task.Delay(TimeSpan.FromSeconds(2));
                k6 = await CallsAsync(duration);
                beside.Add((Value(k6, "op_read", "p(95)"), Value(k6, "added", "p(95)")));
                failed += Value(k6, "failed_calls", "passes");
                // A job that had already ended would make the pair worthless.
                if (await NumberAsync(containers, $"SELECT count(*) FROM portaqor.job WHERE id = '{job}' AND state = 'running'") != 1)
                    throw new InvalidOperationException("The bulk job ended before the calls did.");
                await DrainAsync(containers, TimeSpan.FromMinutes(2));
                rates.Add(await NumberAsync(containers, $"SELECT (result->>'written')::bigint / extract(epoch FROM finished_at - started_at) FROM portaqor.job WHERE id = '{job}'"));

                var loader = containers.GenerateAsync("loader",
                    [
                        $"url={Containers.DataverseAddress}", $"seconds={(int)duration.TotalSeconds + 15}", $"parallel={settings["dop"]}", $"contacts={settings["contacts"]}",
                        $"items={settings["items"]}", $"payload={settings["payload"]}",
                    ], duration + TimeSpan.FromMinutes(2), limited: true);
                await Task.Delay(TimeSpan.FromSeconds(4));
                k6 = await CallsAsync(duration);
                control.Add(Value(k6, "op_read", "p(95)"));
                failed += Value(k6, "failed_calls", "passes");
                await loader;
            }
        });

        for (var pair = 0; pair < alone.Count; pair++)
            Console.WriteLine(string.Create(Invariant, $"  pair {pair + 1}: p95 alone {alone[pair].P95:0.0} ms (added {alone[pair].Added:0.0}), beside {beside[pair].P95:0.0} ms (added {beside[pair].Added:0.0}), bulk {rates[pair]:0} rows/s, beside the loader {control[pair]:0.0} ms"));
        report.Add(new Metric("pages.p95.alone", Math.Round(alone.Average(value => value.P95), 2), "ms", Better.Lower, Slack: 5));
        report.Add(new Metric("pages.p95.bulk", Math.Round(beside.Average(value => value.P95), 2), "ms", Better.Lower, Slack: 5));
        report.Add(new Metric("pages.slowdown", Math.Round(100 * ((beside.Average(value => value.P95) / alone.Average(value => value.P95)) - 1), 1), "%", Better.Lower, Target: 20, Slack: 10));
        report.Add(new Metric("pages.p95.loader", Math.Round(control.Average(), 2), "ms", Better.None));
        report.Add(new Metric("pages.slowdown.loader", Math.Round(100 * ((control.Average() / alone.Average(value => value.P95)) - 1), 1), "%", Better.None));
        report.Add(new Metric("pages.added.p95.alone", Math.Round(alone.Average(value => value.Added), 2), "ms", Better.Lower, Slack: 3));
        report.Add(new Metric("pages.added.p95.bulk", Math.Round(beside.Average(value => value.Added), 2), "ms", Better.Lower, Slack: 5));
        report.Add(new Metric("bulk.rows", Math.Round(rates.Average()), "rows/s", Better.Higher));
        report.Add(new Metric("failed", failed, "calls", Better.Lower, Target: 0));
    }

    // ------------------------------------------------------------------------------------------------ Fairness between portals

    private static async Task FairnessAsync(Containers containers, Settings settings, Report report)
    {
        await PrepareAsync(containers);
        var waiting = settings.Number("waiting");
        var customers = Contact.Read(Path.Combine(containers.Folder, "load", "contacts.json"));
        var partners = Contact.Read(Path.Combine(containers.Folder, "load", "partners.json"));
        using var client = Client(containers);
        var input = new { milliseconds = settings.Number("jobms") };
        // Some more than asked for, because workers take jobs while the others are still started.
        var starts = Math.Min(waiting + 400, customers.Count * 20);
        var clock = Stopwatch.StartNew();
        await Parallel.ForEachAsync(Enumerable.Range(0, starts), new ParallelOptions { MaxDegreeOfParallelism = 32 },
            async (number, _) => await PostJobAsync(client, customers[number % customers.Count], World.Site, World.Origin, "tick", input));
        Console.WriteLine(string.Create(Invariant, $"  {starts} jobs started in {clock.Elapsed.TotalSeconds:0.0} s"));

        var delays = new List<double>();
        double queued = 0;
        await containers.MeasureAsync(report, async () =>
        {
            queued = await NumberAsync(containers, "SELECT count(*) FROM portaqor.job WHERE state = 'queued' AND site = 'customers'");
            await containers.SqlAsync("SELECT pg_stat_statements_reset()");
            for (var probe = 0; probe < settings.Number("probes"); probe++)
            {
                var job = await PostJobAsync(client, partners[probe], World.PartnerSite, World.PartnerOrigin, "tick", input);
                await UntilAsync(containers, $"SELECT count(*) FROM perf.started WHERE job_id = '{job}'", 1, TimeSpan.FromMinutes(1));
                delays.Add(await NumberAsync(containers, $"SELECT {Latency} FROM perf.created c JOIN perf.started s USING (job_id) WHERE job_id = '{job}'"));
                // Not in step with the one second of the jobs.
                await Task.Delay(TimeSpan.FromMilliseconds(1300));
            }
        });

        var sorted = delays.Order().ToList();
        report.Add(new Metric("fairness.waiting", queued, "jobs", Better.Higher, Target: waiting));
        report.Add(new Metric("fairness.start.p50", sorted[sorted.Count / 2], "ms", Better.Lower, Slack: 200));
        report.Add(new Metric("fairness.start.max", sorted[^1], "ms", Better.Lower, Target: 5000, Slack: 500));
        report.Add(new Metric("claim.mean", await NumberAsync(containers,
            "SELECT round(coalesce(sum(total_exec_time) / nullif(sum(calls), 0), 0)::numeric, 3) FROM pg_stat_statements WHERE query LIKE 'WITH RECURSIVE%known_site%'"),
            "ms", Better.Lower, Slack: 2));
        report.Add(new Metric("claim.explain", await ExplainClaimAsync(containers), "ms", Better.Lower, Slack: 5));
        await DiagnosticsAsync(containers);
    }

    /// <summary>
    /// The plan of the claim with the waiting jobs in the table, in a transaction that is taken back. The limits are wide, so that the claim
    /// really picks jobs. The statement is the one of the product, taken from its assembly.
    /// </summary>
    private static async Task<double> ExplainClaimAsync(Containers containers)
    {
        var sql = (string)typeof(PortaqorBuilder).Assembly.GetType("Portaqor.Traverse.EngineSql", throwOnError: true)!
            .GetField("Claim", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
        var plan = await containers.SqlAsync($$"""
            BEGIN;
            PREPARE claim (int, uuid, text[], text[], int[], text[], int[], int[], int[], int, int, interval, int, int, int, jsonb) AS {{sql}};
            EXPLAIN (ANALYZE, BUFFERS) EXECUTE claim (8, '00000000-0000-0000-0000-000000000001', '{main,main}', '{customers,partners}', '{1000,1000}',
                '{tick}', '{1}', '{1}', '{2147483647}', 1000, 1000, '60 seconds', 1000, 1000, 1000, '{}');
            ROLLBACK;
            """);
        await File.WriteAllTextAsync(Path.Combine(containers.Folder, "claim-plan.txt"), plan);
        var line = plan.Split('\n').First(l => l.TrimStart().StartsWith("Execution Time:", StringComparison.Ordinal));
        return Number(line.Split(':')[1].Replace("ms", "", StringComparison.Ordinal).Trim());
    }

    // ------------------------------------------------------------------------------------------------ Job stress

    private static async Task StressAsync(Containers containers, Settings settings, Report report)
    {
        await PrepareAsync(containers);
        var rate = settings.Number("rate");
        var peak = settings.Number("peak");
        double baseSeconds = settings.Time("base").TotalSeconds, ramp = settings.Time("ramp").TotalSeconds, hold = settings.Time("hold").TotalSeconds;
        // The calm part, against which the recovery is judged, begins after ten seconds and needs a full ten.
        if (baseSeconds < 20) throw new InvalidOperationException("base must be at least 20s.");
        var drop = baseSeconds + ramp + hold;
        var total = drop + settings.Time("back").TotalSeconds;
        Stage[] stages =
        [
            new(baseSeconds, rate), new(ramp, peak, Ramp: true), new(hold, peak), new(settings.Time("back").TotalSeconds, rate),
        ];

        JsonNode k6 = null!;
        await containers.MeasureAsync(report, async () =>
        {
            using var over = new CancellationTokenSource();
            var watching = WatchWaitsAsync(containers, over.Token);
            k6 = await containers.K6Async("jobs.js", Jobs(containers, 0, stages), TimeSpan.FromSeconds(total) + TimeSpan.FromMinutes(2));
            await DrainAsync(containers, TimeSpan.FromMinutes(5));
            await over.CancelAsync();
            await watching;
        });

        // For every ten seconds of new jobs: how many, how late their handlers started, and how many handlers started then.
        var buckets = (await containers.SqlAsync($"""
            WITH job AS (
                SELECT pg_xact_commit_timestamp(c.xmin) AS committed, s.at AS started FROM perf.created c JOIN perf.started s USING (job_id)
            ), zero AS (SELECT min(committed) AS at FROM job),
            new AS (
                SELECT floor(extract(epoch FROM committed - zero.at) / 10)::int AS bucket, count(*) AS jobs,
                       percentile_cont(0.95) WITHIN GROUP (ORDER BY extract(epoch FROM started - committed) * 1000) AS p95
                  FROM job, zero GROUP BY 1
            ), done AS (
                SELECT floor(extract(epoch FROM started - zero.at) / 10)::int AS bucket, count(*) AS jobs FROM job, zero GROUP BY 1
            )
            SELECT b, coalesce(new.jobs, 0), round(coalesce(new.p95, 0)::numeric, 1), coalesce(done.jobs, 0)
              FROM generate_series(0, (SELECT max(bucket) FROM done)) b
              LEFT JOIN new ON new.bucket = b LEFT JOIN done ON done.bucket = b ORDER BY b
            """)).Split('\n').Select(line => line.Trim().Split('|').Select(Number).ToArray())
            .Select(row => new Bucket((int)row[0] * 10, row[1], row[2], Value(k6, $"api_b{(int)row[0]:00}", "p(95)"), row[3])).ToList();
        await File.WriteAllTextAsync(Path.Combine(containers.Folder, "buckets.json"), JsonSerializer.Serialize(buckets, JsonSerializerOptions.Web));
        foreach (var bucket in buckets)
            Console.WriteLine(string.Create(Invariant, $"  {bucket.Second,4} s: {bucket.New,6} new, start p95 {bucket.StartP95,8:0} ms, call p95 {bucket.CallP95,7:0.0} ms, {bucket.Done,6} started"));

        // Before the load changes: the calm part, without its first ten seconds.
        var calm = buckets.Where(b => b.Second >= 10 && b.Second + 10 <= baseSeconds).ToList();
        var startNormal = Math.Max(100, (1.2 * calm.Max(b => b.StartP95)) + 20);
        var callNormal = (1.2 * calm.Max(b => b.CallP95)) + 20;
        // The seconds after the drop until every later ten seconds are normal again. The last, incomplete bucket is left out.
        double Recovery(Func<Bucket, bool> isNormal)
        {
            var later = buckets.Where(b => b.Second >= drop && b.Second + 10 <= total).ToList();
            var bad = later.FindLastIndex(b => !isNormal(b));
            return bad < 0 ? 0 : bad == later.Count - 1 ? settings.Time("back").TotalSeconds + 1 : later[bad].Second + 10 - drop;
        }

        var accepted = Value(k6, "accepted", "count");
        var succeeded = await NumberAsync(containers, "SELECT count(*) FROM portaqor.job WHERE state = 'succeeded'");
        report.Add(new Metric("jobs.accepted", accepted, "jobs", Better.None));
        report.Add(new Metric("jobs.limited", Value(k6, "limited", "count"), "calls", Better.None));
        report.Add(new Metric("jobs.refused", Value(k6, "refused", "count"), "calls", Better.Lower, Target: 0));
        report.Add(new Metric("jobs.lost", Math.Max(0, accepted - succeeded), "jobs", Better.Lower, Target: 0));
        report.Add(new Metric("jobs.twice", await NumberAsync(containers, "SELECT count(*) FROM (SELECT 1 FROM perf.started GROUP BY job_id HAVING count(*) > 1) x"), "jobs", Better.Lower, Target: 0));
        report.Add(new Metric("jobs.capacity", Math.Round(buckets.Where(b => b.Second + 10 <= total).Max(b => b.Done) / 10, 1), "jobs/s", Better.Higher));
        report.Add(new Metric("start.p95.calm", calm.Max(b => b.StartP95), "ms", Better.Lower, Slack: 50));
        report.Add(new Metric("start.p95.worst", buckets.Max(b => b.StartP95), "ms", Better.None));
        report.Add(new Metric("recovery.start", Recovery(b => b.StartP95 <= startNormal), "s", Better.Lower, Target: 60, Slack: 10));
        report.Add(new Metric("recovery.call", Recovery(b => b.CallP95 <= callNormal), "s", Better.Lower, Target: 60, Slack: 10));
        await DiagnosticsAsync(containers);
    }

    /// <summary>Every few seconds: what the connections of the database wait for, and the jobs in the queue, in <c>waits.txt</c>.</summary>
    private static async Task WatchWaitsAsync(Containers containers, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var file = Path.Combine(containers.Folder, "waits.txt");
        while (!cancellationToken.IsCancellationRequested)
        {
            var waits = await containers.SqlAsync("""
                SELECT coalesce(string_agg(line, ', '), '') FROM (
                    SELECT coalesce(wait_event_type || ':' || wait_event, 'running') || ' ' || left(regexp_replace(query, '\s+', ' ', 'g'), 40) || ' x' || count(*) AS line
                      FROM pg_stat_activity WHERE datname = current_database() AND state = 'active' AND pid <> pg_backend_pid()
                     GROUP BY wait_event_type, wait_event, left(regexp_replace(query, '\s+', ' ', 'g'), 40) ORDER BY count(*) DESC) x
                """);
            var queued = await containers.SqlAsync("SELECT count(*) FILTER (WHERE state = 'queued'), count(*) FILTER (WHERE state = 'running') FROM portaqor.job");
            await File.AppendAllTextAsync(file, string.Create(Invariant, $"{clock.Elapsed.TotalSeconds,6:0.0} s queued|running {queued}: {waits}\n"), CancellationToken.None);
            await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None);
        }
    }

    private sealed record Bucket(int Second, double New, double StartP95, double CallP95, double Done);

    // ------------------------------------------------------------------------------------------------ helpers

    private const string Latency = "extract(epoch FROM s.at - pg_xact_commit_timestamp(c.xmin)) * 1000";

    private sealed record Stage(double Seconds, int Rate, bool Ramp = false);

    private static Dictionary<string, string> Jobs(Containers containers, int milliseconds, params Stage[] stages) => new()
    {
        ["BASE"] = containers.Instances[0],
        ["STAGES"] = JsonSerializer.Serialize(stages, JsonSerializerOptions.Web),
        ["MS"] = milliseconds.ToString(Invariant),
    };

    private static async Task PrepareAsync(Containers containers) => await containers.SqlAsync("""
        CREATE EXTENSION IF NOT EXISTS pg_stat_statements;
        CREATE SCHEMA perf;
        CREATE TABLE perf.created (job_id uuid PRIMARY KEY);
        CREATE TABLE perf.started (job_id uuid NOT NULL, at timestamptz NOT NULL DEFAULT clock_timestamp());
        CREATE INDEX ON perf.started (job_id);
        CREATE FUNCTION perf.note() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$ BEGIN INSERT INTO perf.created VALUES (new.id); RETURN NULL; END $$;
        CREATE TRIGGER perf_created AFTER INSERT ON portaqor.job FOR EACH ROW EXECUTE FUNCTION perf.note();
        GRANT USAGE ON SCHEMA perf TO portaqor_service;
        GRANT INSERT ON perf.started TO portaqor_service;
        """);

    /// <summary>What the database spent its time on, and what autovacuum and dead rows look like, beside the logs of the run.</summary>
    private static async Task DiagnosticsAsync(Containers containers)
    {
        // Counted since the start of the server, because the scenario preloads the library.
        await containers.SqlAsync("CREATE EXTENSION IF NOT EXISTS pg_stat_statements");
        var statements = await containers.SqlAsync("""
            SELECT calls, round(total_exec_time::numeric, 0) AS total_ms, round(mean_exec_time::numeric, 3) AS mean_ms, shared_blks_hit, shared_blks_read,
                   left(regexp_replace(query, '\s+', ' ', 'g'), 160)
              FROM pg_stat_statements ORDER BY total_exec_time DESC LIMIT 20
            """);
        var tables = await containers.SqlAsync("""
            SELECT relname, n_live_tup, n_dead_tup, n_tup_ins, n_tup_upd, n_tup_hot_upd, n_tup_del, autovacuum_count, autoanalyze_count,
                   seq_scan, seq_tup_read, idx_scan, pg_table_size(relid) / 1024 AS table_kb, pg_indexes_size(relid) / 1024 AS index_kb
              FROM pg_stat_user_tables WHERE schemaname = 'portaqor' AND n_tup_ins + n_tup_upd + n_tup_del > 0 ORDER BY n_tup_ins + n_tup_upd DESC
            """);
        await File.WriteAllTextAsync(Path.Combine(containers.Folder, "database.txt"),
            "calls|total ms|mean ms|blocks hit|blocks read|statement\n" + statements
            + "\n\ntable|live|dead|inserted|updated|hot updates|deleted|autovacuums|autoanalyzes|seq scans|seq rows|index scans|table kB|index kB\n" + tables + "\n");
    }

    /// <summary>Waits until every job has ended.</summary>
    private static Task DrainAsync(Containers containers, TimeSpan limit) =>
        UntilAsync(containers, "SELECT (NOT EXISTS (SELECT 1 FROM portaqor.job WHERE finished_at IS NULL))::int", 1, limit);

    private static async Task UntilAsync(Containers containers, string sql, double atLeast, TimeSpan limit)
    {
        var clock = Stopwatch.StartNew();
        while (await NumberAsync(containers, sql) < atLeast)
        {
            if (clock.Elapsed > limit) throw new TimeoutException($"Not true after {limit}: {sql}");
            await Task.Delay(250);
        }
    }

    private static HttpClient Client(Containers containers) =>
        new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = containers.Published[0], Timeout = TimeSpan.FromSeconds(30) };

    private static async Task<Guid> PostJobAsync(HttpClient client, Contact contact, string site, string origin, string job, object input)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/{site}/jobs/{job}") { Content = JsonContent.Create(input, input.GetType()) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", contact.Token);
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Portaqor-Client", "1.0.0");
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<double> NumberAsync(Containers containers, string sql) => Number(await containers.SqlAsync(sql));

    private static double Number(string text) => text.Length == 0 ? 0 : double.Parse(text.Trim(), Invariant);

    private static double Value(JsonNode metrics, string metric, string value) => Math.Round(metrics[metric]?["values"]?[value]?.GetValue<double>() ?? 0, 3);
}
