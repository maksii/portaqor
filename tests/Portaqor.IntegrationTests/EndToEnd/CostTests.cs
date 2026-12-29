using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.EndToEnd.DeskWorld;

namespace Portaqor.IntegrationTests.EndToEnd;

/// <summary>How often a piece of work asks Dataverse and PostgreSQL. Another number here is a change that somebody has to want.</summary>
public sealed class CostTests(PostgresFixture postgres)
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false });

    /// <summary>Requests to Dataverse, and commands or batches to PostgreSQL. Roles, permissions and tables are in memory, as during a normal day.</summary>
    [Fact]
    public async Task Each_kind_of_work_needs_exactly_these_requests()
    {
        await using var world = await StartAsync(postgres);
        await Product.WaitForChangeListenerAsync(world.First);
        using var spans = new Spans();
        world.Erp.On("GET", "/prices/SO-1001", _ => new JsonObject { ["amount"] = 1 });
        var tag = world.Dataverse.Add("smp_tag", new { smp_name = "Urgent" });
        var text = ("a.txt", "Invented content"u8.ToArray());
        var csv = ("orders.csv", "SO-1;1"u8.ToArray());
        // Shared reads run outside the requesting trace. Check their actual cost on the server too.
        int Cases() => world.Dataverse.Requests.For("smp_case").Count;
        int Accounts() => world.Dataverse.Requests.For("account").Count;

        // Every kind of question once before, so that everything is in memory.
        await world.RunAsync(Ada, "case.list", new { });
        await world.RunAsync(Bram, "case.read", new { id = OfAda });
        var cases = Cases();
        await world.RunAsync(Ada, "case.comment", new { caseId = OfAda, text = "x" });
        Assert.Equal(5, Cases() - cases);
        await world.RunAsync(Ada, "case.tag", new { caseId = OfBram, tagId = tag });
        await world.RunAsync(null, "case.status", new { caseNumber = "C-1002", postcode = "90102", captcha = "person" });
        await world.RunAsync(Ada, "order.price", new { orderId = FirstOrder });
        var file = (await world.RunAsync(Ada, "case.files.upload", new { recordId = OfAda }, file: text)).Json.GetProperty("id").GetGuid();
        await world.RunAsync(Ada, "case.files.download", new { recordId = OfAda, fileId = file });
        var version = (await world.RunAsync(Ada, "case.read", new { id = OfAda })).Json.GetProperty("@version").GetString();
        var accounts = Accounts();
        await world.StartJobAsync(Ada, "orders.import", new { accountId = North, dryRun = true }, file: csv);
        await DoneAsync();
        Assert.Equal(["pages", "jobs"], world.Dataverse.Requests.For("account").Skip(accounts).Select(request => request.Caller));
        await SendHookAsync("m-0", ActivityTraceId.CreateRandom());
        await DoneAsync();

        var costs = new List<string>();
        await PageAsync("list", "operations/case.list", new { });
        await PageAsync("read", "operations/case.read", new { id = OfAda });
        await PageAsync("create", "operations/case.create", new { title = "x", description = "" });
        cases = Cases();
        await PageAsync("create below a row, message", "operations/case.comment", new { caseId = OfAda, text = "x" });
        Assert.Equal(4, Cases() - cases);
        await PageAsync("update, event, webhook", "operations/case.update", new { caseId = OfAda, title = "x", description = "", version });
        await PageAsync("link", "operations/case.tag", new { caseId = OfAda, tagId = tag });
        await PageAsync("delete, event", "operations/case.delete", new { caseId = OfBram });
        await PageAsync("shared state", "operations/case.typing", new { caseId = OfAda, isTyping = true });
        await PageAsync("call of a service", "operations/order.price", new { orderId = FirstOrder });
        await PageAsync("public", "operations/case.status", new { caseNumber = "C-1001", postcode = "90101", captcha = "person" }, isPublic: true);
        cases = Cases();
        var question = new { scopes = new[] { new { name = "case", key = OfAda } } };
        await PageAsync("question for events", "events", question);
        Assert.Equal(1, Cases() - cases); // The update cleared the grant.
        cases = Cases();
        await PageAsync("repeat question for events", "events", question);
        Assert.Equal(0, Cases() - cases);
        await PageAsync("file list", "operations/case.files.list", new { recordId = OfAda });
        await PageAsync("upload", "operations/case.files.upload", new { recordId = OfAda }, text);
        await PageAsync("download", "operations/case.files.download", new { recordId = OfAda, fileId = file });
        accounts = Accounts();
        await PageAsync("job with a file", "jobs/orders.import", new { accountId = North, dryRun = true }, csv);
        Assert.Equal(0, Accounts() - accounts);
        await PageAsync("public job with a step", "jobs/case.report", new { caseNumber = "C-1001", postcode = "90101", captcha = "person" }, isPublic: true);
        await MeasureAsync("incoming, with a step and an event", trace => SendHookAsync("m-1", trace));

        // The second number for PostgreSQL is the job that follows: the delivery of the webhook, or the job itself.
        string[] expected =
        [
            "list: 1, 0", "read: 1, 0", "create: 1, 2", "create below a row, message: 3, 2", "update, event, webhook: 2, 2 + 2", "link: 3, 2", "delete, event: 2, 2", "shared state: 1, 3",
            "call of a service: 1, 0", "public: 2, 2", "question for events: 0, 0", "repeat question for events: 0, 0", "file list: 2, 0", "upload: 6, 2", "download: 4, 0", "job with a file: 0, 5 + 9",
            "public job with a step: 3, 5 + 2", "incoming, with a step and an event: 2, 1 + 3",
        ];
        Assert.True(costs.SequenceEqual(expected), string.Join('\n', costs));

        Task PageAsync(string kind, string path, object input, (string, byte[])? content = null, bool isPublic = false) => MeasureAsync(kind, async trace =>
        {
            var portal = world.Site().Portal;
            var answer = await new PageCall(world.First.Url, "customers", portal.Url, isPublic ? null : portal.Token(Ada), path, input)
            {
                File = content,
                Change = request =>
                {
                    request.Headers.Add("traceparent", Parent(trace));
                    if (path == "events") request.Headers.Add("Accept", "application/json");
                },
            }.SendAsync();
            Assert.True(answer.Status < 300, $"{kind}: {answer.Text}");
        });

        async Task MeasureAsync(string kind, Func<ActivityTraceId, Task> work)
        {
            var trace = ActivityTraceId.CreateRandom();
            await work(trace);
            await DoneAsync();
            // A span ends shortly after its work.
            await Task.Delay(150, TestContext.Current.CancellationToken);
            var (dataverse, own, jobs) = spans.Of(trace);
            costs.Add($"{kind}: {dataverse}, {own}{(jobs > 0 ? $" + {jobs}" : "")}");
        }

        Task DoneAsync() => Eventually.PassesAsync(async () => Assert.Equal(0, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state IN ('queued', 'running')")));

        async Task SendHookAsync(string id, ActivityTraceId trace)
        {
            const string Body = """{"number":"SO-1001","on":"2026-12-01T08:00:00Z"}""";
            var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(world.First.Url, "/v1/hooks/erp/order.shipped")) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };
            foreach (var (name, value) in new[] { ("webhook-id", id), ("webhook-timestamp", time), ("webhook-signature", Sign(id, time, Body)), ("traceparent", Parent(trace)) }) request.Headers.Add(name, value);
            using var response = await Http.SendAsync(request, TestContext.Current.CancellationToken);
            Assert.Equal(202, (int)response.StatusCode);
        }

        static string Parent(ActivityTraceId trace) => $"00-{trace}-{ActivitySpanId.CreateRandom()}-01";
    }

    /// <summary>
    /// The requests by the trace of the call, and of the jobs that name this trace as their origin. What the product does by itself meanwhile, such as reading
    /// roles again, has another trace.
    /// </summary>
    private sealed class Spans : IDisposable
    {
        private readonly ConcurrentQueue<Activity> _spans = new();
        private readonly ActivityListener _listener;

        public Spans()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name is "Npgsql" or "Microsoft.AspNetCore" or "Portaqor",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _spans.Enqueue,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public (int Dataverse, int Own, int Jobs) Of(ActivityTraceId trace)
        {
            var jobs = _spans.Where(span => span.Links.Any(link => link.Context.TraceId == trace)).Select(span => span.TraceId).ToHashSet();
            return (_spans.Count(span => span.OperationName == "dataverse" && (span.TraceId == trace || jobs.Contains(span.TraceId))), Commands(trace), jobs.Sum(Commands));
        }

        // Without the opening of a connection, which happens now and then.
        private int Commands(ActivityTraceId trace) => _spans.Count(span => span.Source.Name == "Npgsql" && span.TraceId == trace && span.GetTagItem("db.query.text") is not null);

        public void Dispose() => _listener.Dispose();
    }
}
