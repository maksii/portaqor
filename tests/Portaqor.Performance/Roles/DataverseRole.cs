using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Portaqor.Performance.Lab;
using Portaqor.TestKit;

namespace Portaqor.Performance.Roles;

/// <summary>
/// The fake Dataverse of the lab, with TLS on port 8443 and a fixed delay on every request. Port 9000 is its control address for the runner:
/// counted requests, delay, failures and an outage.
/// </summary>
internal static class DataverseRole
{
    public static async Task<int> RunAsync()
    {
        await using var dataverse = new FakeDataverse("main")
        {
            Latency = TimeSpan.FromMilliseconds(double.Parse(Setting("PERF_DELAY_MS"), CultureInfo.InvariantCulture)),
        };
        // The service limits of real Dataverse would end a load test after a few seconds. The recommended parallelism stays a setting.
        dataverse.Limits.RequestsPerFiveMinutes = int.MaxValue;
        dataverse.Limits.RecommendedRequests = int.Parse(Setting("PERF_DOP"), CultureInfo.InvariantCulture);
        // To tell the cost of the fake from that of the product: a read that was answered once is answered again without its lock and its engine.
        dataverse.RepeatReads = Environment.GetEnvironmentVariable("PERF_REPEAT") == "1";
        Fill(dataverse, int.Parse(Setting("PERF_CONTACTS"), CultureInfo.InvariantCulture), int.Parse(Setting("PERF_ITEMS"), CultureInfo.InvariantCulture),
            int.Parse(Setting("PERF_PAYLOAD"), CultureInfo.InvariantCulture));

        using var certificate = X509Certificate2.CreateFromPemFile("/certs/server.pem", "/certs/server.key");
        await dataverse.StartAsync(new IPEndPoint(IPAddress.Any, 8443), new Uri(Environment.GetEnvironmentVariable("PERF_URL") ?? "https://dataverse:8443"), certificate);

        if (Sampler.On) new Thread(() => Probe(dataverse)) { IsBackground = true }.Start();
        var counts = new Counts();
        using var stop = new CancellationTokenSource();
        var draining = counts.DrainAsync(dataverse, stop.Token);
        await using var control = Control(dataverse, counts);
        await control.RunAsync("http://0.0.0.0:9000");
        await stop.CancelAsync();
        await draining;
        return 0;
    }

    /// <summary>
    /// The fake runs one request at a time behind one lock. How long a waiter waits for it says how much of a slow answer is the fake itself.
    /// </summary>
    private static void Probe(FakeDataverse dataverse)
    {
        const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        var store = typeof(FakeDataverse).GetProperty("Store", Hidden)!.GetValue(dataverse)!;
        var gate = (Lock)store.GetType().GetProperty("Gate", Hidden)!.GetValue(store)!;
        while (true)
        {
            var from = System.Diagnostics.Stopwatch.GetTimestamp();
            gate.Enter();
            gate.Exit();
            Sampler.Add("lockwait", System.Diagnostics.Stopwatch.GetElapsedTime(from).TotalMilliseconds);
            Thread.Sleep(5);
        }
    }

    private static string Setting(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"{name} is not set.");

    private static void Fill(FakeDataverse d, int contacts, int items, int payload)
    {
        d.Table("perf_Item", t => t.Text("perf_Payload", 100_000).Lookup("perf_ContactId", "contact", "perf_contact_perf_item"), name: "perf_Name");
        var site = d.Site(World.Site, DataModel.Standard, World.WebsiteId);
        var member = site.Role("Member", authenticated: true);
        site.Permission("Own items", World.Table, Scope.Contact, Rights.Read | Rights.Write | Rights.Create | Rights.Append | Rights.AppendTo, [member],
            "perf_contact_perf_item");
        if (Setting("PERF_SITES") == "2")
            d.Site(World.PartnerSite, DataModel.Standard, World.PartnerWebsiteId).Role("Member", authenticated: true);

        var text = new string('x', payload);
        for (var i = 0; i < contacts; i++)
        {
            var contact = World.Contact(i);
            d.Add("contact", contact, new { firstname = "Load", lastname = $"Contact {i}" });
            for (var j = 0; j < items; j++)
                d.Add(World.Table, World.Item(i, j), new { perf_name = $"Item {i}.{j}", perf_payload = text, perf_contactid = contact });
        }

        Endurance.EnduranceDataverse.AddTables(d);
        foreach (var (name, client) in new[] { ("pages", World.PagesApplication), ("jobs", World.JobsApplication) })
        {
            var role = d.AddRole($"Portaqor {name}").Grant(Rights.All, [.. d.Tables.Keys]).GrantServiceUser();
            d.Application(name, client, role);
        }
    }

    private static WebApplication Control(FakeDataverse d, Counts counts)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        var app = builder.Build();
        app.MapGet("/ready", () => "ready");
        app.MapGet("/stats", (long? since) => counts.Read(since ?? 0));
        app.MapPost("/reset", () => counts.Reset());
        app.MapPost("/delay", (double ms) => { d.Latency = TimeSpan.FromMilliseconds(ms); });
        app.MapPost("/available", (bool value) => { d.Available = value; });
        // For example /fault?kind=throttled&times=100&table=perf_item&retry=5. Without times it lasts until /clear.
        app.MapPost("/fault", (string kind, int? times, string? table, double? retry, double? ms) =>
        {
            var after = retry is { } seconds ? TimeSpan.FromSeconds(seconds) : (TimeSpan?)null;
            var fault = kind switch
            {
                "throttled" => Fault.Throttled(after),
                "unavailable" => Fault.Unavailable(after),
                "drop" => Fault.DropBefore(),
                "drop-after" => Fault.DropAfterwards(),
                "delay" => Fault.Delay(TimeSpan.FromMilliseconds(ms ?? 1000)),
                _ => null,
            };
            if (fault is null) return Results.BadRequest("kind is throttled, unavailable, drop, drop-after or delay.");
            if (table is null) d.Faults.Add(fault, _ => true, times ?? int.MaxValue);
            else d.Faults.On(table, fault, times ?? int.MaxValue);
            return Results.Ok();
        });
        app.MapPost("/clear", () => d.Faults.Clear());
        Endurance.EnduranceDataverse.Map(app, d);
        return app;
    }

    /// <summary>Requests since the last reset, in total, for each table and for each second.</summary>
    private sealed class Counts
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<string, long> _tables = new(StringComparer.Ordinal);
        private readonly Dictionary<long, long> _seconds = [];
        private readonly Dictionary<string, long> _kinds = new(StringComparer.Ordinal);
        private long _requests;
        private long _operations;
        private long _since = Stopwatch.GetTimestamp();

        public async Task DrainAsync(FakeDataverse d, CancellationToken cancellationToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken)) Add(d.Requests.Take());
            }
            catch (OperationCanceledException)
            {
                // The process stops.
            }
        }

        private void Add(IReadOnlyList<DataverseRequest> requests)
        {
            lock (_lock)
            {
                foreach (var request in requests)
                {
                    _requests++;
                    // One entry for each request that was sent, with the tables of a batch.
                    var kind = request.Table == "$batch"
                        ? $"$batch {string.Join('+', request.Parts.Select(part => part.Table).Distinct().Order(StringComparer.Ordinal))}{Asked(request)}"
                        : $"{request.Method} {request.Table}";
                    _kinds[kind] = _kinds.GetValueOrDefault(kind) + 1;
                    var second = (long)Stopwatch.GetElapsedTime(_since, request.ArrivedAt).TotalSeconds;
                    if (second >= 0) _seconds[second] = _seconds.GetValueOrDefault(second) + 1;
                    foreach (var operation in request.Table == "$batch" ? request.Parts : [request])
                    {
                        _operations++;
                        var key = $"{operation.Method} {operation.Table}";
                        _tables[key] = _tables.GetValueOrDefault(key) + 1;
                    }
                }
            }
        }

        /// <summary>For a read of contact facts whether it asks for one contact or for many.</summary>
        private static string Asked(DataverseRequest request)
        {
            var contacts = request.Parts.FirstOrDefault(part => part.Table == "contact");
            if (contacts is null) return "";
            return contacts.DecodedAddress.Split("<value").Length - 1 > 1 ? " (several contacts)" : " (one contact)";
        }

        public object Read(long since)
        {
            lock (_lock)
            {
                var length = Stopwatch.GetElapsedTime(_since).TotalSeconds;
                // The most in any ten seconds that have ended, from the second "since" on.
                long busiest = 0;
                for (var from = since; from + 10 <= length; from++)
                    busiest = Math.Max(busiest, Enumerable.Range(0, 10).Sum(i => _seconds.GetValueOrDefault(from + i)));
                return new { requests = _requests, operations = _operations, seconds = length, busiestTenSeconds = busiest, byTable = new Dictionary<string, long>(_tables), byRequest = new Dictionary<string, long>(_kinds) };
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                _tables.Clear();
                _kinds.Clear();
                _seconds.Clear();
                _requests = _operations = 0;
                _since = Stopwatch.GetTimestamp();
            }
        }
    }
}
