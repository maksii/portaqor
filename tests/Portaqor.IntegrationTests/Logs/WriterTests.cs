using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Hosting;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Scry;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Logs;

/// <summary>What the staff page needs must never cost a page anything.</summary>
public sealed class WriterTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.Parse("0c000000-0000-4000-8000-0000000000a1");

    /// <summary>For 20 calls on a busy machine. A call that waited for the locked table would wait until the test releases it.</summary>
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(10);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_slow_or_missing_database_delays_no_answer_and_the_entries_come_later()
    {
        var direct = await Schema.CreateDatabaseAsync(postgres);
        await using var proxy = new CutConnection(new NpgsqlConnectionStringBuilder(direct).Port);
        await using var product = await StartAsync(new NpgsqlConnectionStringBuilder(direct) { Port = proxy.Port, Timeout = 2 }.ConnectionString);
        using var test = new TestDatabase(direct);
        using var client = product.Client(Ada);
        await FailAsync(client);
        await Eventually.TrueAsync(async () => await CountAsync(test) == 1);

        await using (var connection = await test.Database.Source.OpenConnectionAsync(Token))
        await using (var transaction = await connection.BeginTransactionAsync(Token))
        {
            await using (var command = new NpgsqlCommand("LOCK TABLE portaqor.request_problem IN ACCESS EXCLUSIVE MODE", connection)) await command.ExecuteNonQueryAsync(Token);
            Assert.InRange(await FailAsync(client, 20), TimeSpan.Zero, Short);
            await Task.Delay(1200, Token);
            Assert.InRange(await FailAsync(client, 20), TimeSpan.Zero, Short);
        }

        await Eventually.TrueAsync(async () => await CountAsync(test) == 41);
        proxy.IsDown = true;
        Assert.InRange(await FailAsync(client, 20), TimeSpan.Zero, Short);
        await Task.Delay(1200, Token);
        proxy.IsDown = false;

        await Eventually.TrueAsync(async () => await CountAsync(test) == 61, TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Whoever_finds_a_failed_request_also_finds_its_log()
    {
        await using var product = await StartAsync();
        using var test = new TestDatabase(product.Database);
        using var client = product.Client(Ada);

        await using (var connection = await test.Database.Source.OpenConnectionAsync(Token))
        await using (var transaction = await connection.BeginTransactionAsync(Token))
        {
            await using (var command = new NpgsqlCommand("LOCK TABLE portaqor.log_entry IN ACCESS EXCLUSIVE MODE", connection)) await command.ExecuteNonQueryAsync(Token);
            await FailAsync(client);
            await Eventually.TrueAsync(async () => (bool)(await test.ScalarAsync(
                "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE NOT granted AND relation = to_regclass('portaqor.log_entry'))"))!);
            Assert.Equal(0, await CountAsync(test));
        }

        await Eventually.TrueAsync(async () => await CountAsync(test) == 1);
        Assert.True((bool)(await test.ScalarAsync(
            "SELECT EXISTS (SELECT 1 FROM portaqor.log_entry JOIN portaqor.request_problem USING (reference))"))!);
    }

    [Fact]
    public async Task A_value_that_PostgreSQL_refuses_does_not_hide_the_others()
    {
        await using var product = await StartAsync();
        using var test = new TestDatabase(product.Database);
        var queue = product.Services.GetRequiredService<JournalQueue>();

        queue.Add(Problem("R-1", "{}"));
        queue.Add(Problem("R-2", "no json"));
        queue.Add(Problem("R-3", "{}"));

        await Eventually.TrueAsync(async () => await CountAsync(test) == 2);
        Assert.Equal("R-1 R-3", await test.ScalarAsync("SELECT string_agg(reference, ' ' ORDER BY reference) FROM portaqor.request_problem"));
        await Eventually.TrueAsync(() => product.Logs.ToString().Contains("1 entries for the staff page were lost", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_numbers_of_the_database_are_metrics()
    {
        // The largest, because the products of other tests report to the same meter.
        var measured = new ConcurrentDictionary<string, double>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Portaqor") listener.EnableMeasurementEvents(instrument);
            },
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            measured.AddOrUpdate(string.Join(' ', [instrument.Name, .. tags.ToArray().Select(tag => $"{tag.Value}")]), value, (_, other) => Math.Max(value, other)));
        listener.Start();
        var database = await Schema.CreateDatabaseAsync(postgres);
        using var test = new TestDatabase(database);
        // No worker knows this type, so the job stays.
        await test.ExecuteAsync("""
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, run_after, reference, input)
            VALUES (gen_random_uuid(), 'main', 'customers', 'metered', 1, 'system', 'test', now() - interval '90 seconds', 'R-1', '{}')
            """);
        await test.ExecuteAsync("INSERT INTO portaqor.webhook_endpoint (environment, site, name, paused_at) VALUES ('main', 'customers', 'metered', now())");

        await using var product = await StartAsync(database, services => services.AddSingleton<IDependencyHealth, Limits>());

        await Eventually.TrueAsync(() => measured.Keys.Any(key => key.StartsWith("portaqor.jobs.oldest_ready", StringComparison.Ordinal) && key.EndsWith(" metered", StringComparison.Ordinal)));
        double Of(string start, string end = "") => measured.First(pair => pair.Key.StartsWith(start, StringComparison.Ordinal) && pair.Key.EndsWith(end, StringComparison.Ordinal)).Value;
        Assert.Equal(1, Of("portaqor.jobs.queued", " metered"));
        Assert.Equal(1, Of("portaqor.jobs.ready", " metered"));
        Assert.InRange(Of("portaqor.jobs.oldest_ready", " metered"), 90, 120);
        Assert.True(Of("portaqor.files.slots all") > 0);
        Assert.True(Of("portaqor.database.size") > 1_000_000);
        Assert.Equal(4711, Of("portaqor.dependency.usage limited remaining_requests"));
        Assert.Equal(1, Of("portaqor.webhooks.paused main customers"));
        Assert.Contains("portaqor.events.oldest_waiting", measured.Keys);
    }

    private Task<Product> StartAsync(string? database = null, Action<IServiceCollection>? services = null) => Product.StartAsync(
        postgres,
        p => p.Operation<Words, None>("broken").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Limits(perMinute: 1000).Handle((_, _, _) => throw new InvalidOperationException()),
        new() { Database = database, Services = services ?? (_ => { }), Prepare = site => site.Dataverse.Add("contact", Ada, new { fullname = "Ada" }) });

    private static async Task<TimeSpan> FailAsync(HttpClient client, int times = 1)
    {
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < times; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/customers/operations/broken") { Content = JsonContent.Create(new Words("x")) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            using var answer = await client.SendAsync(request, Token);
            Assert.Equal(500, (int)answer.StatusCode);
        }

        return watch.Elapsed;
    }

    private static async Task<long> CountAsync(TestDatabase test) => (long)(await test.ScalarAsync("SELECT count(*) FROM portaqor.request_problem"))!;

    private static RequestProblem Problem(string reference, string timing) => new()
    {
        Id = Guid.CreateVersion7(), At = TimeProvider.System.GetTimestamp(), Environment = "main", Site = "customers", Operation = "operation x", OriginatorKind = "contact", Code = "failed",
        Status = 500, DurationMs = 1, Timing = timing, Reference = reference,
    };

    private sealed record Words(string Text);

    private sealed class Limits : IDependencyHealth
    {
        public string Name => "limited";

        public IReadOnlyDictionary<string, long> Usage { get; } = new Dictionary<string, long> { ["remaining_requests"] = 4711 };

        public ValueTask<bool> IsAvailableAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);
    }
}
