using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Logs;

/// <summary>What staff can find out about calls of a running service.</summary>
public sealed partial class JournalTests(PostgresFixture postgres)
{
    private const string Secret = "marked-secret-7f3a9c";
    private const string Person = "marked.person@example.com";

    private static readonly Guid Ada = Guid.Parse("0c000000-0000-4000-8000-0000000000a1");

    private static readonly string[] Parts = ["authorization", "dataverse", "service", "database", "code"];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A failed operation starts no job, because both are stored together. So one call fails here, and of the other the job.</summary>
    [Fact]
    public async Task One_reference_joins_the_error_the_log_the_trace_the_job_and_the_audit()
    {
        await using var product = await StartAsync();
        using var test = new TestDatabase(product.Database);
        var spans = new ConcurrentQueue<Activity>();
        using var listener = Listen(spans);
        using var client = product.Client(Ada);

        var failed = await RunAsync(client, "broken");
        await StoredAsync(test, "request_problem", 1);
        var trace = await test.ScalarAsync("SELECT trace_id FROM portaqor.request_problem WHERE reference = $1", Text(failed.Reference));
        await Eventually.TrueAsync(() => Traces(failed.Reference).Count == 1);
        Assert.Equal([trace], Traces(failed.Reference));
        Assert.Equal("operation broken", await AuditAsync(failed.Reference));

        await RunAsync(client, "starts-a-job");
        await Eventually.TrueAsync(async () => await test.ScalarAsync("SELECT state FROM portaqor.job") is "failed");
        var reference = (string)(await test.ScalarAsync("SELECT reference FROM portaqor.job"))!;
        Assert.NotEqual(failed.Reference, reference);
        Assert.Equal("job import, operation starts-a-job", await AuditAsync(reference));
        await Eventually.TrueAsync(() => Traces(reference).Count == 2);
        Assert.All(product.Logs.Entries.Where(entry => entry.Contains("importing", StringComparison.Ordinal)), entry => Assert.Contains($"Reference={reference} ", entry, StringComparison.Ordinal));

        List<string> Traces(string text) => [.. spans.Where(span => span.GetTagItem("portaqor.reference") as string == text).Select(span => span.TraceId.ToHexString())];

        async Task<object?> AuditAsync(string text) => await test.ScalarAsync("SELECT string_agg(operation, ', ' ORDER BY operation) FROM portaqor.audit_entry WHERE reference = $1", Text(text));
    }

    [Fact]
    public async Task Everything_about_a_call_is_found_by_its_reference()
    {
        await using var product = await StartAsync();
        using var test = new TestDatabase(product.Database);
        using var client = product.Client(Ada);

        await RunAsync(client, "good");
        var denied = await RunAsync(client, "staff-only");
        var failed = await RunAsync(client, "broken");
        var started = await RunAsync(client, "starts-a-job");

        // A success is in the logs, with operation, rule and outcome.
        var good = Assert.Single(product.Logs.Entries, entry => entry.Contains("operation good ended", StringComparison.Ordinal));
        Assert.Contains("ended: succeeded 200", good, StringComparison.Ordinal);
        Assert.Contains("Rule signed-in", good, StringComparison.Ordinal);

        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.InternalServerError, HttpStatusCode.OK), (denied.Status, failed.Status, started.Status));
        await StoredAsync(test, "request_problem", 2);
        Assert.Equal($"operation staff-only|denied|403|contact|{Ada}|main|customers", await ProblemAsync(denied.Reference));
        Assert.Equal($"operation broken|failed|500|contact|{Ada}|main|customers", await ProblemAsync(failed.Reference));
        Assert.Equal(1L, await CountAsync("audit_entry", failed.Reference));
        // The entries are stored right after the request.
        await Eventually.TrueAsync(async () => (await LogOfAsync(failed.Reference)).Contains("operation broken ended", StringComparison.Ordinal));
        var entries = await LogOfAsync(failed.Reference);
        Assert.Contains("before the failure", entries, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException", entries, StringComparison.Ordinal);

        // The operation, the job that it started and the audit of both.
        var reference = (string)(await test.ScalarAsync("SELECT reference FROM portaqor.job"))!;
        await Eventually.TrueAsync(async () => await test.ScalarAsync("SELECT state FROM portaqor.job") is "failed");
        await Eventually.TrueAsync(async () => (await LogOfAsync(reference)).Contains("job import ended: failed", StringComparison.Ordinal));
        Assert.Equal(2L, await CountAsync("audit_entry", reference));
        Assert.Equal(2, product.Logs.Entries.Count(entry => entry.Contains($"Reference {reference},", StringComparison.Ordinal)));
        Assert.Equal(1, await test.ScalarAsync("SELECT max(attempt) FROM portaqor.log_entry WHERE reference = $1 AND job_id IS NOT NULL", Text(reference)));

        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.log_entry WHERE environment IS NULL OR site IS NULL OR properties ->> 'originator' IS NULL"));

        // Every line that was written during a call says whose call it was.
        var lines = product.Logs.Entries.Where(entry => entry.Contains("Reference=", StringComparison.Ordinal)).ToList();
        Assert.True(lines.Count >= 7, $"{lines.Count} lines");
        Assert.All(lines, line => Assert.All(
            ["Environment=main", "Site=customers", $"Originator=contact:{Ada}", "Work=", "JobId=", "ElapsedMs="], field => Assert.Contains(field, line, StringComparison.Ordinal)));

        async Task<string?> ProblemAsync(string text) => (string?)await test.ScalarAsync(
            "SELECT concat_ws('|', operation, code, status, originator_kind, contact_id, environment, site) FROM portaqor.request_problem WHERE reference = $1", Text(text));

        async Task<string> LogOfAsync(string text) => (string?)await test.ScalarAsync(
            "SELECT string_agg(message || coalesce(exception, ''), E'\\n' ORDER BY id) FROM portaqor.log_entry WHERE reference = $1", Text(text)) ?? "";

        async Task<object?> CountAsync(string table, string text) => await test.ScalarAsync($"SELECT count(*) FROM portaqor.{table} WHERE reference = $1", Text(text));
    }

    [Fact]
    public async Task Secrets_tokens_and_personal_data_reach_no_log_and_no_table()
    {
        await using var product = await StartAsync();
        using var test = new TestDatabase(product.Database);
        using var client = product.Client(Ada);
        var token = client.DefaultRequestHeaders.Authorization!.Parameter!;
        client.DefaultRequestHeaders.Add("Cookie", $"session={Secret}");

        await RunAsync(client, "talkative", Person);
        await RunAsync(client, "good", Person);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token[..^4] + "AAAA");
        Assert.Equal(HttpStatusCode.Unauthorized, (await RunAsync(client, "good", Person)).Status);
        await StoredAsync(test, "request_problem", 1);
        await product.StopAsync();

        var places = new Dictionary<string, string> { ["log"] = product.Logs.ToString() };
        foreach (var table in new[] { "request_problem", "log_entry", "audit_entry", "refusal_count", "request_key" })
            places[table] = (string?)await test.ScalarAsync($"SELECT string_agg(t::text, E'\\n') FROM portaqor.{table} t") ?? "";
        Assert.Contains("[removed]", places["log_entry"], StringComparison.Ordinal);
        Assert.Contains("[removed]", places["log"], StringComparison.Ordinal);
        foreach (var (place, text) in places)
        {
            foreach (var mark in new[] { Secret, token, token.Split('.')[1], Person })
            {
                foreach (var form in new[] { mark, Uri.EscapeDataString(mark), Convert.ToBase64String(Encoding.UTF8.GetBytes(mark)), Convert.ToHexString(Encoding.UTF8.GetBytes(mark)), Convert.ToHexStringLower(Encoding.UTF8.GetBytes(mark)) })
                    Assert.False(text.Contains(form, StringComparison.Ordinal), $"{place} contains {mark}");
            }
        }
    }

    [Fact]
    public async Task What_a_consumer_logs_by_itself_is_stored_without_secrets()
    {
        // This logger belongs to the host, which decides about its own logs.
        ILogger own = null!;
        await using var product = await Product.StartAsync(postgres, p => p.Operation<Words, Words>("own").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle((_, _, _) =>
        {
            LogText(own, $"Password={Secret}");
            throw new InvalidOperationException();
        }));
        product.Dataverse.Add("contact", Ada, new { fullname = "Ada" });
        own = product.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Shop.Orders");
        using var test = new TestDatabase(product.Database);
        using var client = product.Client(Ada);

        Assert.Equal(HttpStatusCode.InternalServerError, (await RunAsync(client, "own")).Status);

        await StoredAsync(test, "log_entry", 1);
        Assert.Equal("Password=[removed]", await test.ScalarAsync("SELECT message FROM portaqor.log_entry WHERE category = 'Shop.Orders'"));
    }

    [Fact]
    public async Task A_trace_shows_where_the_time_of_a_call_went()
    {
        await using var erp = await FakeService.StartAsync();
        erp.Script.Always(Reply.After(TimeSpan.FromMilliseconds(200)));
        await using var product = await StartAsync(erp.Url.AbsoluteUri, isStaff: true);
        var spans = new ConcurrentQueue<Activity>();
        using var listener = Listen(spans);
        using var client = product.Client(Ada);

        for (var i = 0; i < 7; i++) Assert.Equal(HttpStatusCode.OK, (await RunAsync(client, "slow")).Status);

        await Eventually.TrueAsync(() => spans.Count(IsOfCall) == 7);
        var calls = spans.Where(IsOfCall).ToList();
        Assert.All(calls, span =>
        {
            Assert.True(Part(span, "service") > 190);
            Assert.True(Part(span, "code") > 95);
            Assert.True(Part(span, "authorization") > 0);
        });
        // The one in the middle, because the machine can stop for a moment between the end of the measurement and the end of the span.
        var share = calls.Select(span => Parts.Sum(name => Part(span, name)) / span.Duration.TotalMilliseconds).Order().ElementAt(3);
        Assert.InRange(share, 0.95, 1.05);

        static double Part(Activity span, string name) => (double)span.GetTagItem("portaqor.time." + name)!;

        // The check has a span of its own, inside this one.
        static bool IsOfCall(Activity activity) => activity.GetTagItem("portaqor.work") is "operation slow" && activity.GetTagItem("portaqor.reference") is not null;
    }

    [Fact]
    public async Task Metrics_show_calls_errors_and_refusals()
    {
        var measured = new ConcurrentQueue<(string Name, double Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Portaqor") listener.EnableMeasurementEvents(instrument);
            },
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => measured.Enqueue((instrument.Name, value, new(tags.ToArray()))));
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => measured.Enqueue((instrument.Name, value, new(tags.ToArray()))));
        listener.Start();
        // Other tests run at the same time, so the operation and the job type are found nowhere else.
        await using var product = await Product.StartAsync(postgres, p => p.Operation<Words, Words>("metered").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly()
            .Handle((_, input, _) => input.Text == "x" ? throw new InvalidOperationException() : Task.FromResult(input)));
        product.Dataverse.Add("contact", Ada, new { fullname = "Ada" });
        using var client = product.Client(Ada);

        foreach (var text in new[] { "a", "a", "x" }) await RunAsync(client, "metered", text);

        var outcomes = measured.Where(value => value.Name == "portaqor.call.duration" && value.Tags["work"] is "operation metered").Select(value => (string)value.Tags["outcome"]!).Order();
        Assert.Equal(["failed", "succeeded", "succeeded"], outcomes);
        Assert.Contains(measured, value => value.Name == "portaqor.call.time" && value.Tags["work"] is "operation metered" && value.Tags["part"] is "authorization");
        Assert.DoesNotContain(measured, value => value.Tags.Values.Any(tag => $"{tag}".Contains(Ada.ToString(), StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Ten_thousand_calls_without_a_token_are_counted_and_not_stored()
    {
        await using var product = await StartAsync();
        using var test = new TestDatabase(product.Database);
        using var client = product.Client();

        await Parallel.ForAsync(0, 10_000, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = Token }, async (_, token) =>
        {
            using var answer = await client.PostAsync(new Uri("/v1/customers/operations/good", UriKind.Relative), JsonContent.Create(new Words("x")), token);
            Assert.Equal(HttpStatusCode.Unauthorized, answer.StatusCode);
        });
        await product.StopAsync();

        Assert.Equal("main customers Token 10000", await test.ScalarAsync("SELECT string_agg(concat_ws(' ', environment, site, reason, calls), ',') FROM (SELECT environment, site, reason, sum(calls) AS calls FROM portaqor.refusal_count GROUP BY 1, 2, 3) r"));
        Assert.True((long)(await test.ScalarAsync("SELECT count(*) FROM portaqor.refusal_count"))! <= 2);
        foreach (var table in new[] { "request_problem", "log_entry", "audit_entry", "request_key" })
            Assert.Equal((table, 0L), (table, await test.ScalarAsync($"SELECT count(*) FROM portaqor.{table}")));
    }

    [Fact]
    public async Task What_waits_is_stored_at_the_shutdown()
    {
        await using var product = await StartAsync();
        using var test = new TestDatabase(product.Database);
        using var client = product.Client(Ada);

        for (var i = 0; i < 20; i++) await RunAsync(client, "broken");
        await product.StopAsync();

        Assert.Equal(20L, await test.ScalarAsync("SELECT count(*) FROM portaqor.request_problem"));
        Assert.Equal(20L, await test.ScalarAsync("SELECT count(DISTINCT reference) FROM portaqor.log_entry"));
    }

    /// <summary>A script that was put into a portal page acts as the signed-in contact. The limit stops it, and staff find the refusal.</summary>
    [Fact]
    public async Task A_contact_over_the_call_limit_is_refused_and_staff_find_the_refusal()
    {
        await using var product = await Product.StartAsync(
            postgres,
            p => p.Operation<Words, Words>("own").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle((_, input, _) => Task.FromResult(input)),
            new() { Settings = new Dictionary<string, string?> { ["Portaqor:Limits:PerMinute"] = "3" } });
        product.Dataverse.Add("contact", Ada, new { fullname = "Ada" });
        using var test = new TestDatabase(product.Database);
        using var client = product.Client(Ada);

        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, (await RunAsync(client, "own")).Status);
        var refused = await RunAsync(client, "own");

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.Status);
        await StoredAsync(test, "request_problem", 1);
        Assert.Equal($"limited|429|contact|{Ada}", await test.ScalarAsync(
            "SELECT concat_ws('|', code, status, originator_kind, contact_id) FROM portaqor.request_problem WHERE reference = $1", Text(refused.Reference)));
    }

    /// <summary>The name in an address is whatever a caller writes. It must not become a series of a metric, a row or a key that bounds rows.</summary>
    [Fact]
    public async Task Names_that_are_not_registered_are_one_name_in_metrics_and_rows()
    {
        var works = new ConcurrentQueue<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Portaqor" && instrument.Name == "portaqor.call.duration") listener.EnableMeasurementEvents(instrument);
            },
        };
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) => works.Enqueue($"{tags.ToArray().Single(tag => tag.Key == "work").Value}"));
        listener.Start();
        await using var product = await Product.StartAsync(
            postgres,
            p => p.Operation<Words, Words>("own").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle((_, input, _) => Task.FromResult(input)),
            new() { Settings = new Dictionary<string, string?> { ["Portaqor:Limits:PerMinute"] = "3" } });
        product.Dataverse.Add("contact", Ada, new { fullname = "Ada" });
        using var test = new TestDatabase(product.Database);
        using var client = product.Client(Ada);

        for (var i = 0; i < 50; i++)
        {
            foreach (var kind in new[] { "operations", "jobs" })
            {
                using var answer = await client.PostAsync(new Uri($"/v1/customers/{kind}/nobody-{i}", UriKind.Relative), JsonContent.Create(new Words("x")), Token);
                Assert.Contains(answer.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests });
            }
        }

        await product.StopAsync();

        Assert.DoesNotContain(works, work => work.Contains("nobody-", StringComparison.Ordinal));
        // Three calls are denied and the others are over the limit, of which one row in a minute is kept for each name.
        Assert.Equal("unknown limited 1", await test.ScalarAsync(
            "SELECT string_agg(operation || ' ' || code || ' ' || n, ', ' ORDER BY operation) FROM (SELECT operation, code, count(*) AS n FROM portaqor.request_problem WHERE code = 'limited' GROUP BY 1, 2) r"));
        Assert.Equal("unknown", await test.ScalarAsync("SELECT string_agg(DISTINCT operation, ',') FROM portaqor.request_problem"));
    }

    private Task<Product> StartAsync(string erp = "https://erp.example.com", bool isStaff = false) => Product.StartAsync(postgres, Register, new()
    {
        Settings = new Dictionary<string, string?> { ["Portaqor:Services:erp:Url"] = erp, ["Portaqor:Services:erp:AllowedNetworks:0"] = "127.0.0.0/8" },
        Prepare = site =>
        {
            site.Dataverse.Add("contact", Ada, new { fullname = "Ada" });
            var role = site.Website.Role("Staff");
            if (isStaff) site.Website.Assign(Ada, role);
        },
    });

    private static ActivityListener Listen(ConcurrentQueue<Activity> spans)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is "Microsoft.AspNetCore" or "Portaqor",
            Sample = (ref _) => ActivitySamplingResult.AllData,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static void Register(PortaqorBuilder p)
    {
        p.Service("erp", ServiceSignIn.None());
        p.Operation<Words, Words>("good").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle((_, input, _) => Task.FromResult(input));
        p.Operation<Words, Words>("staff-only").WithoutRecord("test").Allow(Rule.Roles("Staff")).ReadOnly().Handle((_, input, _) => Task.FromResult(input));
        p.Operation<Words, Words>("broken").WithoutRecord("test").Allow(Rule.SignedIn()).RequireAudit().Handle((context, _, _) =>
        {
            LogText(context.Logger, "before the failure");
            throw new InvalidOperationException("broken");
        });
        p.Operation<Words, Words>("starts-a-job").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, input, cancellationToken) =>
        {
            await context.Jobs.StartAsync("import", input, cancellationToken);
            return input;
        });
        p.Job<Words, Words>("import").WithoutRecord("test").Allow(Rule.SignedIn()).Attempts(1).Handle((context, _, _) =>
        {
            LogText(context.Logger, "importing");
            throw new PermanentJobException("The file is empty.");
        });
        p.Operation<Words, Words>("talkative").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle((context, _, _) =>
        {
            LogText(context.Logger, $"Connecting with Password={Secret}");
            LogText(context.Logger, $"Authorization: Bearer {Secret}{Secret}");
            throw new InvalidOperationException($"client_secret={Secret} is wrong", new HttpRequestException($"https://erp.example.com/?sig={Secret}"));
        });
        p.Operation<Words, Words>("slow").WithoutRecord("test").Allow(Rule.Roles("Staff")).ReadOnly().Handle(async (context, input, cancellationToken) =>
        {
            using var _ = await context.Service("erp").GetAsync(new Uri("status", UriKind.Relative), cancellationToken);
            await Task.Delay(100, cancellationToken);
            return input;
        });
    }

    private static async Task<(HttpStatusCode Status, string Reference)> RunAsync(HttpClient client, string operation, string text = "x")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/customers/operations/{operation}") { Content = JsonContent.Create(new Words(text)) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var answer = await client.SendAsync(request, Token);
        var body = await answer.Content.ReadAsStringAsync(Token);
        return (answer.StatusCode, answer.IsSuccessStatusCode ? "" : JsonElement.Parse(body).GetProperty("reference").GetString()!);
    }

    private static Task StoredAsync(TestDatabase test, string table, long rows) =>
        Eventually.TrueAsync(async () => await test.ScalarAsync($"SELECT count(*) FROM portaqor.{table}") is long count && count >= rows, what: table);

    private static NpgsqlParameter<string> Text(string value) => new() { TypedValue = value };

    [LoggerMessage(Level = LogLevel.Information, Message = "{Text}")]
    private static partial void LogText(ILogger logger, string text);

    private sealed record Words(string Text);
}
