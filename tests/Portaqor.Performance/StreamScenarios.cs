using System.Globalization;
using System.Net.Http.Json;
using Portaqor.Performance.Roles;
using System.Text.Json;
using System.Text.Json.Nodes;
using Portaqor.Performance.Lab;
using Portaqor.TestKit;

namespace Portaqor.Performance;

/// <summary>
/// The scenarios of live streams. One run goes through phases: open, idle, events to a share of the streams, one
/// message to all of them, the loss of an instance, and close. A phase of length 0 is left out. Nothing is warmed up first and no sample is left
/// out: the delay counts every event of its phase, from the handler that sent it to the page that got it.
/// </summary>
internal static class StreamScenarios
{
    private static Dictionary<string, string> Of(params (string Name, string Value)[] own)
    {
        // follow: what every stream follows beside the messages to its contact. events: messages a second to the contacts of every 1/share-th
        // stream, 0 for one each second. news: the time between two messages that every stream gets.
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["warmup"] = "0s", ["streams"] = "500", ["contacts"] = "500", ["items"] = "1", ["ramp"] = "500", ["follow"] = "item,news",
            ["settle"] = "0s", ["idle"] = "0s", ["duration"] = "60s", ["share"] = "0.1", ["events"] = "0", ["fanout"] = "0s", ["news"] = "1s",
            ["lost"] = "", ["down"] = "30s", ["after"] = "60s",
            // Where the pages are: 1, one generator beside the runner; a number, so many generators, each in a container of its own; beside,
            // one for each instance, which reaches it over localhost.
            ["clients"] = "1",
            // Calls a second that need no Dataverse, sent to the instances while events arrive and while messages to all arrive: what a large
            // delivery costs the other calls. 0: none.
            ["calls"] = "0", ["steps"] = "", ["step"] = "30s", ["recovery"] = "90s", ["extra"] = "0",
            // All streams are opened and closed this often: what stays in use after each time shows whether memory grows with them.
            ["cycles"] = "1",
        };
        foreach (var (name, value) in own) settings[name] = value;
        return settings;
    }

    public static readonly IReadOnlyList<Scenario> All =
    [
        new("streams", "Open streams that receive events: a short check of the lab", Of(("duration", "30s"), ("fanout", "10s"), ("after", "5s")), RunAsync),
        new("streams-5000", "5,000 streams on one instance, idle and with one event a second to a tenth of them",
            Of(("streams", "5000"), ("contacts", "5000"), ("idle", "60s"), ("fanout", "60s")), RunAsync),
        new("streams-15000", "15,000 streams on three instances, and all again after one instance is lost",
            // Three generators: one that receives all 15,000 streams gets them seconds late while it has processor to spare, so it would measure itself.
            Of(("instances", "3"), ("streams", "15000"), ("contacts", "15000"), ("idle", "60s"), ("fanout", "60s"), ("lost", "host-2"), ("clients", "3")), RunAsync),
        new("streams-contacts", "10,000 idle streams from 5,000 contacts on two instances, following contacts and jobs",
            Of(("instances", "2"), ("streams", "10000"), ("contacts", "5000"), ("follow", "job"), ("ramp", "200"), ("settle", "60s"), ("idle", "10m"),
                ("duration", "0s")), RunAsync),
        new("streams-stress", "More events than promised until the delay breaks, then back to normal",
            Of(("streams", "5000"), ("contacts", "5000"), ("duration", "30s"), ("steps", "events:1000,2000,4000,8000,16000;news:500ms,250ms,100ms"),
                ("extra", "200")), RunAsync),
    ];

    private static async Task RunAsync(Containers containers, Settings settings, Report report)
    {
        var streams = settings.Number("streams");
        var ramp = double.Parse(settings["ramp"], CultureInfo.InvariantCulture);
        var share = double.Parse(settings["share"], CultureInfo.InvariantCulture);
        var events = double.Parse(settings["events"], CultureInfo.InvariantCulture);
        if (events <= 0) events = streams * share;
        var opening = TimeSpan.FromSeconds(streams / ramp);
        var immediate = settings.All.GetValueOrDefault("immediate") == "true";
        var stressEnds = new Dictionary<string, long>(StringComparer.Ordinal);

        var timeline = new List<(string Time, string What)>();
        void Say(string what)
        {
            timeline.Add((DateTime.UtcNow.ToString("HH:mm:ss.f", CultureInfo.InvariantCulture), what));
            Console.WriteLine($"   {timeline[^1].Time} {what}");
        }

        var memory = new Dictionary<string, List<JsonNode>>(StringComparer.Ordinal);
        async Task MemoryAsync(string name, bool collect)
        {
            var values = new List<JsonNode>();
            for (var i = 1; i <= settings.Number("instances"); i++) values.Add(await containers.HostGetAsync(i, $"perf/memory?collect={(collect ? "true" : "false")}"));
            memory[name] = values;
            Say($"memory {name}: {string.Join(", ", values.Select(v => $"{v["cgroup"]!.GetValue<long>() >> 20} MB ({v["heap"]!.GetValue<long>() >> 20} MB heap)"))}");
        }

        double Memory(string name, string value) => memory[name].Sum(node => node[value]!.GetValue<double>());

        JsonNode result = null!;
        await containers.MeasureAsync(report, async () =>
        {
            using var pages = await Generators.StartAsync(containers, settings, streams);
            Task PostAsync(string path) => pages.PostAsync(path);
            Task<JsonNode> GetAsync(string path) => pages.GetAsync(path);

            // Waits until the number of open streams is reached, and returns the seconds it took.
            async Task<double> ConnectedAsync(int count, TimeSpan limit)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (true)
                {
                    var status = await GetAsync("status");
                    if (status["connected"]!.GetValue<int>() >= count) return Math.Round(clock.Elapsed.TotalSeconds, 1);
                    if (clock.Elapsed > limit)
                    {
                        Say($"only {status["connected"]} of {count} streams are open after {limit.TotalSeconds} s: {status["messages"]!.ToJsonString()}");
                        return -1;
                    }

                    await Task.Delay(250);
                }
            }

            async Task OpenAsync(int cycle)
            {
                await pages.OpenAsync(streams, ramp);
                Say($"opening {streams} streams at {ramp} a second");
                var seconds = await ConnectedAsync(streams, opening + TimeSpan.FromMinutes(3));
                RecordOpening(report, cycle, seconds);
                Say(seconds < 0 ? "stream opening timed out" : $"open after {seconds} s");
            }

            // Until no event is on its way any more, or none has arrived for 15 seconds.
            async Task DrainAsync()
            {
                var (last, since) = (-1L, DateTime.UtcNow);
                while (true)
                {
                    await Task.Delay(1000);
                    var status = await GetAsync("status");
                    var received = status["received"]!.GetValue<long>();
                    if (received >= status["expected"]!.GetValue<long>() && status["sending"]!.GetValue<int>() == 0) return;
                    if (received != last) (last, since) = (received, DateTime.UtcNow);
                    else if (DateTime.UtcNow - since > TimeSpan.FromSeconds(15)) return;
                }
            }

            Task EventsAsync(double rate) => pages.EventsAsync(rate, share);
            Task NewsAsync(TimeSpan every) => pages.NewsAsync(every);

            async Task CallsAsync(string phase, int rate, TimeSpan length)
            {
                var metrics = await containers.K6Async("pages.js", new Dictionary<string, string>
                {
                    ["BASES"] = string.Join(',', containers.Instances), ["MIX"] = """[{"op":"ping","weight":1}]""", ["RATE"] = rate.ToString(CultureInfo.InvariantCulture),
                    ["DURATION"] = $"{(int)length.TotalSeconds}s", ["VUS_READY"] = rate.ToString(CultureInfo.InvariantCulture),
                }, length + TimeSpan.FromMinutes(2));
                foreach (var (value, label) in new[] { ("p(50)", "p50"), ("p(95)", "p95"), ("p(99)", "p99") })
                    report.Add(new Metric($"{phase}.calls.{label}", Math.Round(metrics["ok"]?["values"]?[value]?.GetValue<double>() ?? 0, 3), "ms", Better.None));
            }

            async Task PhaseAsync(string name, TimeSpan length, double rate, TimeSpan news, string? recoveryName = null)
            {
                if (length <= TimeSpan.Zero) return;
                await PostAsync($"window?name={name}");
                Say($"{name}: {length.TotalSeconds} s, {rate:0} events/s{(news > TimeSpan.Zero ? $", one message to all every {news.TotalMilliseconds:0} ms" : "")}");
                await EventsAsync(rate);
                await NewsAsync(news);
                var calls = int.Parse(settings["calls"], CultureInfo.InvariantCulture);
                if (calls > 0 && name is "events" or "news") await CallsAsync(name, calls, length);
                else await Task.Delay(length);
                if (name.StartsWith("stress-", StringComparison.Ordinal))
                {
                    // Use the same epoch as event timestamps. Mark the drop before any control requests or waiting for outstanding deliveries.
                    var stopped = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    stressEnds.Add(name, stopped);
                    if (recoveryName is not null) stressEnds.Add(recoveryName, stopped);
                }

                await EventsAsync(0);
                await NewsAsync(TimeSpan.Zero);
                if (recoveryName is null || !immediate) await DrainAsync();
            }

            await MemoryAsync("before", collect: true);
            await OpenAsync(1);
            var opened = await containers.DataverseAsync(HttpMethod.Get, "stats");
            report.Add(new Metric("dataverse.open", opened!["requests"]!.GetValue<double>(), "requests", Better.None));

            if (settings.Time("settle") > TimeSpan.Zero)
            {
                Say($"settling for {settings["settle"]}");
                await Task.Delay(settings.Time("settle"));
            }

            if (settings.Time("idle") > TimeSpan.Zero)
            {
                await PostAsync("window?name=idle");
                var start = (await containers.DataverseAsync(HttpMethod.Get, "stats"))!;
                Say($"idle for {settings["idle"]}");
                await Task.Delay(settings.Time("idle"));
                var from = (long)Math.Ceiling(start["seconds"]!.GetValue<double>());
                var end = (await containers.DataverseAsync(HttpMethod.Get, $"stats?since={from}"))!;
                var seconds = end["seconds"]!.GetValue<double>() - start["seconds"]!.GetValue<double>();
                var perSecond = Math.Round((end["requests"]!.GetValue<double>() - start["requests"]!.GetValue<double>()) / seconds, 3);
                var busiest = end["busiestTenSeconds"]!.GetValue<double>() / 10;
                // The number is promised only for contacts and jobs; records that are followed are asked about for each contact.
                double? promise = settings["follow"] == "job" ? 2 : null;
                report.Add(new Metric("dataverse.idle", perSecond, "1/s", Better.Lower, Target: promise, Slack: 0.2));
                report.Add(new Metric("dataverse.idle.busiest10s", busiest, "1/s", Better.Lower, Target: promise, Slack: 0.2));
                var kinds = end["byRequest"]!.AsObject().Select(entry => (entry.Key, Count: entry.Value!.GetValue<long>() - (start["byRequest"]![entry.Key]?.GetValue<long>() ?? 0)))
                    .Where(entry => entry.Count > 0).Select(entry => $"{entry.Count} x {entry.Key}");
                Say($"Dataverse while idle: {perSecond} requests/s, {busiest} in the busiest 10 s: {string.Join(", ", kinds)}");
            }

            await MemoryAsync("open", collect: false);

            await PhaseAsync("events", settings.Time("duration"), events, TimeSpan.Zero);
            await PhaseAsync("news", settings.Time("fanout"), 0, settings.Time("news"));

            if (settings["steps"].Length > 0)
            {
                foreach (var part in settings["steps"].Split(';').Select(text => text.Split(':')))
                {
                    var recoveryName = $"recovery-{part[0]}";
                    var steps = part[1].Split(',');
                    for (var i = 0; i < steps.Length; i++)
                    {
                        var step = steps[i];
                        var isNews = part[0] == "news";
                        await PhaseAsync($"stress-{part[0]}-{step}", settings.Time("step"), isNews ? 0 : double.Parse(step, CultureInfo.InvariantCulture),
                            isNews ? Settings.Duration(step) : TimeSpan.Zero, i == steps.Length - 1 ? recoveryName : null);
                    }

                    // Back to the normal load between the two kinds of stress, so that each recovery is seen.
                    await PhaseAsync(recoveryName, settings.Time("recovery"), events, TimeSpan.Zero);
                }

                if (settings.Number("extra") > 0)
                {
                    await PostAsync("window?name=extra");
                    await pages.OpenAsync(streams + settings.Number("extra"), ramp);
                    Say($"{settings["extra"]} streams more than the limit");
                    await Task.Delay(TimeSpan.FromSeconds(20));
                    await PhaseAsync("extra-events", TimeSpan.FromSeconds(30), events, TimeSpan.Zero);
                }
            }

            double? recovery = null;
            if (settings["lost"].Length > 0)
            {
                var lost = settings["lost"];
                await PostAsync("window?name=lost");
                await EventsAsync(events);
                await Task.Delay(TimeSpan.FromSeconds(5));
                Say($"{lost} is killed");
                await containers.KillAsync(lost);
                await Task.Delay(settings.Time("down"));
                var during = (await GetAsync("status"))["connected"]!.GetValue<int>();
                report.Add(new Metric("lost.connected.down", during, "streams", Better.None));
                Say($"{during} streams are open {settings["down"]} later; {lost} starts again");
                await containers.ResumeAsync(lost);
                recovery = await ConnectedAsync(streams, TimeSpan.FromMinutes(4));
                if (recovery >= 0) Say($"all streams are open {recovery} s after the restart");
                else Say("stream recovery timed out");
                await Task.Delay(TimeSpan.FromSeconds(10));
                await EventsAsync(0);
                await DrainAsync();
            }

            await PostAsync("window?name=close");
            await MemoryAsync("end", collect: true);
            await PostAsync("close");
            Say($"closed; memory after {settings["after"]}");
            await Task.Delay(settings.Time("after"));
            await MemoryAsync("closed", collect: false);
            await MemoryAsync("closed.collected", collect: true);
            result = await pages.ResultAsync();
            foreach (var (name, stopped) in stressEnds)
            {
                if (result["windows"]![name] is { } window) window["stressStoppedAt"] = stopped;
            }
            if (recovery is { } back) RecordRecovery(report, back, result["windows"]!["lost"]!);
            foreach (var (name, value, unit) in pages.OfEach) report.Add(new Metric(name, value, unit, Better.None));

            for (var cycle = 2; cycle <= settings.Number("cycles"); cycle++)
            {
                await PostAsync($"window?name=cycle{cycle}");
                await OpenAsync(cycle);
                await EventsAsync(events);
                await Task.Delay(TimeSpan.FromSeconds(10));
                await EventsAsync(0);
                await DrainAsync();
                await PostAsync("close");
                await Task.Delay(settings.Time("after"));
                await MemoryAsync($"cycle{cycle}", collect: true);
                report.Add(new Metric($"cycle{cycle}.heap", Math.Round(Memory($"cycle{cycle}", "heap") / (1 << 20), 1), "MB", Better.None));
                report.Add(new Metric($"cycle{cycle}.memory", Math.Round(Memory($"cycle{cycle}", "cgroup") / (1 << 20)), "MB", Better.None));
            }
        });

        var folder = containers.Folder;
        await File.WriteAllTextAsync(Path.Combine(folder, "streams.json"), new JsonObject
        {
            ["timeline"] = new JsonArray([.. timeline.Select(entry => (JsonNode)$"{entry.Time} {entry.What}")]),
            ["memory"] = new JsonObject(memory.Select(entry => KeyValuePair.Create<string, JsonNode?>(entry.Key, new JsonArray([.. entry.Value.Select(v => v.DeepClone())])))),
            ["client"] = result.DeepClone(),
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        Judge(report, result, settings, streams, Memory);
    }

    internal static void RecordOpening(Report report, int cycle, double seconds)
    {
        var name = cycle == 1 ? "open" : $"cycle{cycle}.open";
        report.Add(new Metric($"{name}.seconds", seconds, "s", Better.None));
        report.Add(new Metric($"{name}.timeouts", seconds < 0 ? 1 : 0, "timeouts", Better.Lower, Target: 0));
    }

    internal static void RecordRecovery(Report report, double back, JsonNode lost)
    {
        // ConnectedAsync returns -1 on timeout. A shorter time alone would look like an improvement.
        report.Add(new Metric("lost.back", back, "s", Better.Lower, Slack: 10));
        report.Add(new Metric("lost.timeouts", back < 0 ? 1 : 0, "timeouts", Better.Lower, Target: 0));
        report.Add(new Metric("lost.publishFailed", lost["publishFailed"]!.GetValue<long>(), "calls", Better.None));
        report.Add(new Metric("lost.refused", lost["refused"]!.GetValue<long>(), "answers", Better.None));
        report.Add(new Metric("lost.failures", lost["failures"]!.GetValue<long>(), "attempts", Better.None));
    }

    internal static void RecordStressRecovery(Report report, string name, long droppedAt, double normalP95, JsonArray slices, TimeSpan duration)
    {
        var limit = Math.Max(normalP95 * 1.2, normalP95 + 50);
        // The last slice that was slow decides, so that one fast slice in between does not count as recovered.
        var slow = slices.ToList().FindLastIndex(slice => slice!["p95"]!.GetValue<double>() > limit);
        if (slices.Count > 0)
        {
            // Keep the original count of ten-second slices for comparisons with earlier runs.
            var seconds = slow == slices.Count - 1 ? duration.TotalSeconds : (slow + 1) * 10;
            report.Add(new Metric($"{name}.seconds", seconds, "s", Better.Lower, Target: 60, Slack: 10));
        }

        // Empty intervals are absent from the slices. Count the whole interval from the load drop to the first send in the sustained recovery.
        var first = slow + 1 < slices.Count ? slices[slow + 1]!["firstSent"]!.GetValue<long>() : -1;
        var observed = first >= droppedAt && normalP95 >= 0;
        report.Add(new Metric($"{name}.unobserved", observed ? 0 : 1, "windows", Better.Lower, Target: 0));
        if (observed) report.Add(new Metric($"{name}.elapsed", (first - droppedAt) / 1000d, "s", Better.Lower, Target: 60, Slack: 10));
    }

    internal static void RecordStreamTotals(Report report, IReadOnlyList<JsonNode> windows)
    {
        // The original comparison covers position resets only. Keep diagnostics across every phase separate from the ordinary-load gates.
        long Sum(string key) => windows.Sum(window => window[key]!.GetValue<long>());
        var positions = Sum("resetsPosition");
        var delayed = Sum("resetsDelayed");
        report.Add(new Metric("total.resets", positions, "resets", Better.Lower, Slack: 1));
        report.Add(new Metric("total.resets.delayed", delayed, "resets", Better.None));
        report.Add(new Metric("all.resets", positions + delayed, "resets", Better.None));
        report.Add(new Metric("all.refused", Sum("refused"), "answers", Better.None));
        report.Add(new Metric("all.failures", Sum("failures"), "attempts", Better.None));
        report.Add(new Metric("all.unauthorized", Sum("unauthorized"), "answers", Better.None));
        report.Add(new Metric("all.publishFailed", Sum("publishFailed"), "calls", Better.None));
        foreach (var window in windows)
        {
            var count = window["resetsDelayed"]!.GetValue<long>();
            if (count > 0) report.Add(new Metric($"{window["name"]}.resets.delayed", count, "resets", Better.None));
        }
    }

    private static void Judge(Report report, JsonNode result, Settings settings, int streams, Func<string, string, double> memory)
    {
        var windows = result["windows"]!.AsObject().Select(entry => entry.Value!).ToList();
        double Of(JsonNode window, string value) => window[value]!.GetValue<double>();
        double Total(Func<JsonNode, bool> which, string value) => windows.Where(which).Sum(window => Of(window, value));
        static string Name(JsonNode window) => window["name"]!.GetValue<string>();

        // Streams that are lost on purpose, or refused because they are more than allowed, are no failures of the product.
        bool Ordinary(JsonNode window) => Name(window) is not ("lost" or "close" or "extra" or "extra-events");
        report.Add(new Metric("streams.ready", Math.Min(result["ready"]!.GetValue<double>(), streams), "streams", Better.Higher, Target: streams));
        report.Add(new Metric("streams.failures", Total(Ordinary, "failures"), "streams", Better.Lower, Target: 0));
        report.Add(new Metric("streams.refused", Total(Ordinary, "refused"), "answers", Better.Lower, Target: 0));
        report.Add(new Metric("total.publishFailed", Total(Ordinary, "publishFailed"), "events", Better.Lower, Target: 0));
        report.Add(new Metric("total.missing", windows.Where(window => Name(window) is not ("extra" or "extra-events")).Sum(window => Math.Max(0, Of(window, "expected") - Of(window, "received"))),
            "events", Better.Lower, Target: 0));
        RecordStreamTotals(report, windows);

        // Zero publications would otherwise pass the missing-event check. Check the actual audience independently of the generator's estimate.
        if (bool.TryParse(settings.Instance.GetValueOrDefault("Perf__Broadcast"), out var broadcast) && broadcast && settings.Time("fanout") > TimeSpan.Zero)
        {
            var sent = Total(window => Name(window) == "news", "news");
            var received = Total(window => Name(window) == "news", "received");
            report.Add(new Metric("broadcast.published", sent, "messages", Better.Higher, Target: 1));
            report.Add(new Metric("broadcast.deliveryDifference", Math.Abs(sent * streams - received), "events", Better.Lower, Target: 0));
        }

        var normal = windows.FirstOrDefault(window => Name(window) == "events");
        foreach (var window in windows.Where(window => Of(window, "expected") > 0))
        {
            var name = Name(window);
            // The promise of one second is for events and for the message to all, not while an instance is gone or the load is beyond the promise.
            double? promise = name is "events" or "news" ? 1000 : null;
            var better = name.StartsWith("stress", StringComparison.Ordinal) ? Better.None : Better.Lower;
            report.Add(new Metric($"{name}.received", Of(window, "received"), "events", Better.None));
            report.Add(new Metric($"{name}.missing", Math.Max(0, Of(window, "expected") - Of(window, "received")), "events", Better.None));
            report.Add(new Metric($"{name}.p50", Of(window, "p50"), "ms", Better.None));
            report.Add(new Metric($"{name}.p95", Of(window, "p95"), "ms", better, Target: promise, Slack: 50));
            report.Add(new Metric($"{name}.p99", Of(window, "p99"), "ms", better, Slack: 100));
            report.Add(new Metric($"{name}.max", Of(window, "max"), "ms", Better.None));
            if (name.StartsWith("stress-", StringComparison.Ordinal) && window["slices"]!.AsArray() is { Count: > 0 } sent)
            {
                var last = sent.Max(slice => slice!["lastReceived"]!.GetValue<long>());
                var elapsed = last - sent[0]!["firstSent"]!.GetValue<long>();
                var after = Math.Max(0, last - window["stressStoppedAt"]!.GetValue<long>());
                report.Add(new Metric($"{name}.drain", after / 1000d, "s", Better.None));
                if (elapsed > 0) report.Add(new Metric($"{name}.delivered", Math.Round(1000 * Of(window, "received") / elapsed, 1), "events/s", Better.None));
            }
        }

        // Time from the end of the stress until a slice of ten seconds is as fast as the normal load again, with the margin of the lab.
        foreach (var window in windows.Where(window => Name(window).StartsWith("recovery-", StringComparison.Ordinal)))
        {
            var baseline = normal is null || Of(normal, "received") == 0 ? -1 : Of(normal, "p95");
            RecordStressRecovery(report, Name(window), window["stressStoppedAt"]!.GetValue<long>(), baseline, window["slices"]!.AsArray(), settings.Time("recovery"));
        }

        var open = memory("open", "cgroup") - memory("before", "cgroup");
        report.Add(new Metric("memory.stream", Math.Round(open / streams / 1024, 2), "KB", Better.Lower, Slack: 5));
        report.Add(new Metric("memory.stream.sockets", Math.Round((memory("open", "sockets") - memory("before", "sockets")) / streams / 1024, 2), "KB", Better.None));
        report.Add(new Metric("memory.stream.heap", Math.Round((memory("end", "heap") - memory("before", "heap")) / streams / 1024, 2), "KB", Better.Lower, Slack: 3));
        report.Add(new Metric("memory.before", Math.Round(memory("before", "cgroup") / (1 << 20)), "MB", Better.None));
        report.Add(new Metric("memory.open", Math.Round(memory("open", "cgroup") / (1 << 20)), "MB", Better.Lower, Slack: 100));
        report.Add(new Metric("memory.closed", Math.Round(memory("closed", "cgroup") / (1 << 20)), "MB", Better.None));
        report.Add(new Metric("memory.closed.collected", Math.Round(memory("closed.collected", "cgroup") / (1 << 20)), "MB", Better.None));
        // What stays in use after all streams are closed, above the state before the first: a leak shows here.
        report.Add(new Metric("heap.left", Math.Round((memory("closed.collected", "heap") - memory("before", "heap")) / (1 << 20), 1), "MB", Better.Lower, Slack: 20));
    }

    /// <summary>The load generators of one run, as if they were one: they split the streams and the events, and their counts are added.</summary>
    private sealed class Generators : IDisposable
    {
        private readonly List<HttpClient> _clients;
        private readonly int _streams;

        private Generators(List<HttpClient> clients, int streams) => (_clients, _streams) = (clients, streams);

        /// <summary>With several generators, what each of them saw by its own clock, and how far the clocks of the instances are from it.</summary>
        public List<(string Name, double Value, string Unit)> OfEach { get; } = [];

        public static async Task<Generators> StartAsync(Containers containers, Settings settings, int streams)
        {
            var addresses = await containers.StartStreamGeneratorsAsync(settings["clients"], settings["follow"].Split(','));
            var pages = new Generators([.. addresses.Select(address =>
                new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = address, Timeout = TimeSpan.FromMinutes(3) })], streams);
            if (pages._clients.Count == 1 && settings["clients"] == "1") return pages;

            // Each generator has contacts of its own.
            var contacts = Contact.Read(Path.Combine(containers.Folder, "load", "contacts.json"));
            var share = contacts.Count / pages._clients.Count;
            for (var i = 0; i < pages._clients.Count; i++)
            {
                using var response = await pages._clients[i].PostAsJsonAsync($"contacts?first={i * share}", contacts.Skip(i * share).Take(share), JsonSerializerOptions.Web);
                response.EnsureSuccessStatusCode();
                foreach (var (clock, instance) in JsonNode.Parse(await pages._clients[i].GetStringAsync(new Uri("clock", UriKind.Relative)))!.AsArray()
                             .Select((node, at) => (node!, at + 1)))
                {
                    var name = settings["clients"] == "beside" ? $"client{i + 1}" : $"client{i + 1}.instance{instance}";
                    pages.OfEach.Add(($"{name}.clock.offset", clock["offset"]!.GetValue<double>(), "ms"));
                    pages.OfEach.Add(($"{name}.clock.way", clock["way"]!.GetValue<double>(), "ms"));
                }
            }

            return pages;
        }

        private static async Task PostAsync(HttpClient client, string path)
        {
            using var response = await client.PostAsync(new Uri(path, UriKind.Relative), null);
            response.EnsureSuccessStatusCode();
        }

        public async Task PostAsync(string path)
        {
            // One after the other, so that a window has the same number in every generator.
            foreach (var client in _clients) await PostAsync(client, path);
        }

        private int Part(int streams, int i) => (streams / _clients.Count) + (i < streams % _clients.Count ? 1 : 0);

        public Task OpenAsync(int streams, double rate) => Task.WhenAll(_clients.Select((client, i) =>
            PostAsync(client, string.Create(CultureInfo.InvariantCulture, $"open?streams={Part(streams, i)}&rate={rate / _clients.Count}"))));

        public Task EventsAsync(double rate, double share) => Task.WhenAll(_clients.Select(client =>
            PostAsync(client, string.Create(CultureInfo.InvariantCulture, $"events?rate={rate / _clients.Count}&share={share}"))));

        /// <summary>One generator sends the message to all, and counts what all of them should get.</summary>
        public Task NewsAsync(TimeSpan every) => PostAsync(_clients[0],
            string.Create(CultureInfo.InvariantCulture, $"news?every={every.TotalMilliseconds}&followers={(_clients.Count > 1 ? _streams : 0)}"));

        public async Task<JsonNode> GetAsync(string path)
        {
            var all = await Task.WhenAll(_clients.Select(async client => JsonNode.Parse(await client.GetStringAsync(new Uri(path, UriKind.Relative)))!));
            if (all.Length == 1) return all[0];
            var sum = new JsonObject();
            foreach (var name in new[] { "opened", "ready", "connected", "jobs", "refused", "expected", "received", "sending", "failures" })
                sum[name] = (int)all.Sum(node => node[name]!.GetValue<long>());
            sum["messages"] = all[0]["messages"]!.DeepClone();
            return AsRead(sum);
        }

        /// <summary>A number that was put into a node can be read only as the type it was put in; one that was parsed, as any.</summary>
        private static JsonNode AsRead(JsonNode node) => JsonNode.Parse(node.ToJsonString())!;

        /// <summary>Counts are added. A time is that of the generator with the worst one, so that no two clocks are mixed in one number.</summary>
        public async Task<JsonNode> ResultAsync()
        {
            var all = await Task.WhenAll(_clients.Select(async client => JsonNode.Parse(await client.GetStringAsync(new Uri("result", UriKind.Relative)))!));
            if (all.Length == 1) return all[0];
            var windows = new JsonObject();
            foreach (var (name, first) in all[0]["windows"]!.AsObject())
            {
                var own = all.Select(node => node["windows"]![name]!).ToList();
                var merged = first!.DeepClone();
                foreach (var count in new[] { "published", "publishFailed", "news", "expected", "received", "reconnects", "refused", "failures", "resetsPosition", "resetsDelayed", "unauthorized" })
                    merged[count] = own.Sum(node => node[count]!.GetValue<long>());
                foreach (var time in new[] { "p50", "p95", "p99", "max" }) merged[time] = own.Max(node => node[time]!.GetValue<double>());
                merged["slices"] = new JsonArray([.. own.SelectMany(node => node["slices"]!.AsArray()).GroupBy(slice => slice!["from"]!.GetValue<long>()).OrderBy(group => group.Key)
                    .Select(group => (JsonNode)new JsonObject
                    {
                        ["from"] = group.Key, ["received"] = group.Sum(slice => slice!["received"]!.GetValue<long>()), ["p95"] = group.Max(slice => slice!["p95"]!.GetValue<double>()),
                        ["firstSent"] = group.Min(slice => slice!["firstSent"]!.GetValue<long>()), ["lastReceived"] = group.Max(slice => slice!["lastReceived"]!.GetValue<long>()),
                    })]);
                windows[name] = merged;
                if (name is "events" or "news")
                {
                    for (var i = 0; i < own.Count; i++)
                        foreach (var time in new[] { "p50", "p95" }) OfEach.Add(($"client{i + 1}.{name}.{time}", own[i][time]!.GetValue<double>(), "ms"));
                }
            }

            return AsRead(new JsonObject
            {
                ["opened"] = all.Sum(node => node["opened"]!.GetValue<int>()), ["ready"] = all.Sum(node => node["ready"]!.GetValue<int>()),
                ["messages"] = all[0]["messages"]!.DeepClone(), ["windows"] = windows,
            });
        }

        public void Dispose()
        {
            foreach (var client in _clients) client.Dispose();
        }
    }
}
