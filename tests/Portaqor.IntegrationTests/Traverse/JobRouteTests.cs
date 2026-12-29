using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>Jobs as pages use them: the whole product with two instances, over HTTP.</summary>
public sealed class JobRouteTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.NewGuid();
    private static readonly Guid Ben = Guid.NewGuid();

    /// <summary>A form of the tests. <c>Code</c> is needed once.</summary>
    internal sealed record Form(string Text, string Code);

    internal sealed class CodeRule : IAccessEvaluator
    {
        public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) =>
            Task.FromResult(question.Input is Form { Code: "right" } ? AccessAnswer.Allow() : AccessAnswer.Deny("Wrong code."));
    }

    private static void Register(PortaqorBuilder p)
    {
        p.Job<Note, Answer>("approve").WithoutRecord("test").Allow(Rule.Roles("Buyer")).StartableByPages().Input<Note>("decision").Handle(async (c, input, cancellationToken) =>
        {
            await c.ReportAsync(new JobProgress(40, "Waits for you", new { rows = 7 }), cancellationToken);
            var decision = await c.WaitForAsync<Note>("decision", TimeSpan.FromHours(1), cancellationToken);
            return new Answer($"{input.Text} {decision.Value.Text}");
        });
        p.Job<Note, Answer>("strict").WithoutRecord("test").Allow(Rule.Roles("Buyer")).MaxDecisionAge(TimeSpan.Zero).StartableByPages().Input<Note>("decision")
            .Handle(async (c, _, cancellationToken) => await c.WaitForAsync<Note>("decision", TimeSpan.FromHours(1), cancellationToken) is var decision ? new Answer(decision.Value.Text) : null!);
        p.Job<Note, Answer>("long").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().SharedWith("partners").OnSites("customers").Handle(async (_, _, cancellationToken) =>
        {
            await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
            return new Answer("");
        });
        p.Job<Note, Answer>("send").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Watch(Rule.SignedIn()).Cancel(Rule.Owner()).Input<Note>("go").Handle(SendAsync);
        p.Job<Form, Answer>("form").WithoutRecord("test").Allow(Rule.Custom<CodeRule>()).StartableByPages().Input<Note>("more").Public(new PublicLimits(4, 10, 1000, 1000), input => input.Text)
            .Handle(async (c, input, cancellationToken) => new Answer($"{input.Text} {(await c.WaitForAsync<Note>("more", TimeSpan.FromHours(1), cancellationToken)).Value.Text}"));
    }

    private static async Task<Answer> SendAsync(JobContext context, Note input, CancellationToken stop)
    {
        await context.WaitForAsync<Note>("go", TimeSpan.FromHours(1), stop);
        await context.DisallowCancelAsync(stop);
        await context.WaitForAsync<Note>("go", TimeSpan.FromHours(1), stop);
        return new Answer(input.Text);
    }

    private async Task<World> StartAsync()
    {
        var dataverse = await new FakeDataverse("main").StartAsync();
        var portals = new[] { await new FakePortal().StartAsync(), await new FakePortal().StartAsync() };
        var customers = dataverse.Site("customers", DataModel.Standard);
        var partners = dataverse.Site("partners", DataModel.Standard);
        foreach (var contact in new[] { Ada, Ben }) dataverse.Add("contact", contact, new { firstname = "Test", lastname = "Person", emailaddress1 = $"{contact:N}@example.com" });
        customers.Assign(Ada, customers.Role("Buyer")).Assign(Ben, dataverse.Rows("adx_webrole").Single(role => (string?)role["adx_name"] == "Buyer").Id);
        var first = await Product.StartAsync(postgres, Register, new ProductOptions
        {
            Sites = [new ProductSite("customers", dataverse, customers, portals[0]), new ProductSite("partners", dataverse, partners, portals[1])],
            Settings = new Dictionary<string, string?> { ["Portaqor:Limits:FailedPublicCall"] = "00:00:00.050" },
        });
        return new World(first, await first.StartAnotherAsync(), [dataverse, .. portals]);
    }

    [Fact]
    public async Task Reload_can_find_an_accepted_start_on_another_host_without_starting_or_reading_the_job_again()
    {
        await using var world = await StartAsync();
        var key = PageWorld.NewKey();
        Task<PageAnswer> RecoverAsync(Guid user, string type = "approve", string site = "customers") =>
            world.PostAsync(user, $"job-starts/{type}", new { }, site, key: key, on: world.Second);

        Assert.Equal(204, (await RecoverAsync(Ada)).Status);
        var started = await world.PostAsync(Ada, "jobs/approve", new Note("one"), key: key);
        Assert.Equal(202, started.Status);
        var recovered = await RecoverAsync(Ada);
        Assert.Equal(200, recovered.Status);
        Assert.Equal(started.Json.GetProperty("id").GetGuid(), recovered.Json.GetProperty("id").GetGuid());
        Assert.Equal(["id"], recovered.Json.EnumerateObject().Select(member => member.Name));
        Assert.Equal(204, (await RecoverAsync(Ben)).Status);
        Assert.Equal(204, (await RecoverAsync(Ada, "long")).Status);
        Assert.Equal(204, (await RecoverAsync(Ada, site: "partners")).Status);
        Assert.Equal(400, (await world.PostAsync(Ada, "job-starts/approve", new { text = "unexpected" }, key: key)).Status);
        Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job"));
        Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.request_key"));
        await world.QueryAsync<int>("UPDATE portaqor.request_key SET created_at = now() - interval '2 days' RETURNING 1");
        Assert.Equal(204, (await RecoverAsync(Ada)).Status);
    }

    [Fact]
    public async Task Visitor_recovery_needs_the_job_key_and_does_not_repeat_the_public_form()
    {
        await using var world = await StartAsync();
        var key = PageWorld.NewKey();
        var started = await world.PostAsync(null, "jobs/form", new Form("report", "right"), key: key);
        Assert.Equal(202, started.Status);
        const string path = "job-starts/form";
        Assert.Equal(401, (await world.PostAsync(null, path, new { }, key: key)).Status);
        Assert.Equal(400, (await world.PostAsync(null, path, new { }, jobKey: PageWorld.NewKey(), key: key)).Status);
        var recovered = await world.PostAsync(null, path, new { }, jobKey: key, key: key, on: world.Second);
        Assert.Equal(200, recovered.Status);
        Assert.Equal(started.Json.GetProperty("id").GetGuid(), recovered.Json.GetProperty("id").GetGuid());
        Assert.Equal(204, (await world.PostAsync(Ada, path, new { }, key: key)).Status);
        Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job"));
    }

    [Fact]
    public async Task A_job_that_wants_fresh_decisions_gets_them_for_reading_cancelling_and_answering()
    {
        await using var world = await StartAsync();
        await Product.WaitForChangeListenerAsync(world.First);
        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var type in new[] { "approve", "strict" })
        {
            ids[type] = (await world.PostAsync(Ada, $"jobs/{type}", new Note("one"))).Json.GetProperty("id").GetGuid();
            await Eventually.PassesAsync(async () => Assert.Equal("waiting", (await world.GetAsync(Ada, $"jobs/{ids[type]}")).Json.GetProperty("state").GetString()));
        }

        var portal = world.First.Site.Website;
        portal.Unassign(Ada, portal.Role("Buyer"));

        // The age of the settings, as before. A fresh answer for the other job is news for this one too, so it comes first.
        Assert.Equal(202, (await world.PostAsync(Ada, $"jobs/{ids["approve"]}/input", new { name = "decision", value = new Note("yes") })).Status);
        var strict = ids["strict"];
        Assert.Equal("403 denied", (await world.PostAsync(Ada, $"jobs/{strict}/input", new { name = "decision", value = new Note("yes") })).Outcome);
        Assert.Equal("403 denied", (await world.PostAsync(Ada, $"jobs/{strict}/cancel", new { })).Outcome);
        Assert.Equal("403 denied", (await world.GetAsync(Ada, $"jobs/{strict}")).Outcome);
        Assert.DoesNotContain(strict, (await world.GetAsync(Ada, "jobs")).Json.GetProperty("items").EnumerateArray().Select(job => job.GetProperty("id").GetGuid()));
        Assert.Equal("waiting", await world.QueryAsync<string>($"SELECT state FROM portaqor.job WHERE id = '{strict}'"));
    }

    [Fact]
    public async Task A_page_starts_follows_and_answers_a_job()
    {
        await using var world = await StartAsync();
        var start = await world.PostAsync(Ada, "jobs/approve", new Note("two chairs"));
        Assert.Equal(202, start.Status);
        var id = start.Json.GetProperty("id").GetGuid();
        // At once, on the other instance.
        var job = await world.GetAsync(Ada, $"jobs/{id}", on: world.Second);
        Assert.Equal((200, "approve"), (job.Status, job.Json.GetProperty("type").GetString()));

        await Eventually.PassesAsync(async () => Assert.Equal("waiting", (await world.GetAsync(Ada, $"jobs/{id}")).Json.GetProperty("state").GetString()));
        var waiting = (await world.GetAsync(Ada, $"jobs/{id}")).Json;
        Assert.True(waiting.GetProperty("version").GetInt32() >= job.Json.GetProperty("version").GetInt32());
        Assert.Equal(job.Reference, waiting.GetProperty("reference").GetString());
        Assert.False(waiting.TryGetProperty("publicStart", out _));
        Assert.Equal("decision", waiting.GetProperty("waitingFor").GetString());
        Assert.Equal((40, "Waits for you", 7), (waiting.GetProperty("percent").GetInt32(), waiting.GetProperty("step").GetString(), waiting.GetProperty("data").GetProperty("rows").GetInt32()));
        Assert.InRange(waiting.GetProperty("deadline").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddMinutes(55), DateTimeOffset.UtcNow.AddMinutes(65));

        // Nobody else sees it, and everybody gets the same answer as for a job that does not exist.
        var unknown = await world.GetAsync(Ben, $"jobs/{Guid.NewGuid()}");
        foreach (var answer in new[]
        {
            await world.GetAsync(Ben, $"jobs/{id}"), await world.GetAsync(Ada, $"jobs/{id}", "partners"), await world.PostAsync(Ben, $"jobs/{id}/cancel", new { }),
            await world.PostAsync(Ben, $"jobs/{id}/input", new { name = "decision", value = new Note("no") }), await world.PostAsync(Ben, $"jobs/{id}/input", new { name = "other", value = new Note("no") }),
            await world.GetAsync(Ada, "jobs/123"), await world.GetAsync(Ada, $"jobs/{id:N}"),
        })
        {
            Assert.Equal("403 denied", answer.Outcome);
            Assert.Equal(unknown.Json.EnumerateObject().Select(member => member.Name), answer.Json.EnumerateObject().Select(member => member.Name));
            Assert.Equal(unknown.Text.Replace(unknown.Reference, "", StringComparison.Ordinal), answer.Text.Replace(answer.Reference, "", StringComparison.Ordinal));
        }

        Assert.Equal(401, (await world.GetAsync(null, $"jobs/{id}")).Status);

        // Wrong inputs change nothing.
        Assert.Equal("400 invalid", (await world.PostAsync(Ada, $"jobs/{id}/input", new { name = "other", value = new Note("") })).Outcome);
        Assert.Equal("400 invalid", (await world.PostAsync(Ada, $"jobs/{id}/input", new { name = "decision", value = new { text = "x", more = 1 } })).Outcome);
        Assert.Equal("400 invalid", (await world.PostAsync(Ada, $"jobs/{id}/input", """{"name":"decision","value":{"text":"a","text":"b"}}""")).Outcome);
        Assert.Equal("400 invalid", (await world.PostAsync(Ada, $"jobs/{id}/input", new { name = "decision" })).Outcome);
        Assert.Equal("400 invalid", (await world.PostAsync(Ada, $"jobs/{id}/input", new { name = "decision", value = new Note("yes") }, key: "short")).Outcome);

        // One key, sent several times to both instances: used once.
        var key = PageWorld.NewKey();
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(number =>
            world.PostAsync(Ada, $"jobs/{id}/input", new { name = "decision", value = new Note("yes") }, key: key, on: number % 2 == 0 ? world.First : world.Second)));
        Assert.All(answers, answer => Assert.Equal((202, "{}"), (answer.Status, answer.Text)));
        await Eventually.PassesAsync(async () => Assert.Equal("succeeded", (await world.GetAsync(Ada, $"jobs/{id}")).Json.GetProperty("state").GetString()));
        Assert.Equal("two chairs yes", (await world.GetAsync(Ada, $"jobs/{id}")).Json.GetProperty("result").GetProperty("text").GetString());
        Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job_input"));
        // The same request later still has its answer, another one does not.
        Assert.Equal(202, (await world.PostAsync(Ada, $"jobs/{id}/input", new { name = "decision", value = new Note("yes") }, key: key)).Status);
        var second = (await world.PostAsync(Ada, "jobs/approve", new Note("a table"))).Json.GetProperty("id").GetGuid();
        Assert.Equal("422 key_reused", (await world.PostAsync(Ada, $"jobs/{second}/input", new { name = "decision", value = new Note("yes") }, key: key)).Outcome);
        Assert.Equal("409 conflict", (await world.PostAsync(Ada, $"jobs/{id}/input", new { name = "decision", value = new Note("yes") })).Outcome);

        // The start, the input and the end.
        Assert.Equal(["job approve succeeded", "job.input succeeded", "job approve succeeded"],
            await world.ListAsync($"SELECT operation || ' ' || outcome FROM portaqor.audit_entry WHERE job_id = '{id}' ORDER BY id"));
    }

    [Fact]
    public async Task A_page_lists_and_cancels_its_own_jobs()
    {
        await using var world = await StartAsync();
        var ids = new List<Guid>();
        for (var number = 0; number < 3; number++) ids.Add((await world.PostAsync(Ada, "jobs/long", new Note($"{number}"))).Json.GetProperty("id").GetGuid());
        await world.PostAsync(Ben, "jobs/long", new Note(""));
        Assert.Equal(Enumerable.Reverse(ids), (await world.GetAsync(Ada, "jobs")).Json.GetProperty("items").EnumerateArray().Select(job => job.GetProperty("id").GetGuid()));
        Assert.Empty((await world.GetAsync(Ada, "jobs", "partners")).Json.GetProperty("items").EnumerateArray());
        Assert.Equal(401, (await world.GetAsync(null, "jobs", jobKey: PageWorld.NewKey())).Status);

        // A running one is asked to stop, on whichever instance it runs, and also from the site it is shared with.
        await Eventually.PassesAsync(async () => Assert.Equal(3L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'running'")));
        foreach (var id in ids) Assert.Equal((202, "{}"), await StatusAsync(world.PostAsync(Ada, $"jobs/{id}/cancel", new { }, id == ids[0] ? "partners" : "customers")));
        await Eventually.PassesAsync(async () => Assert.Equal(3L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'cancelled'")), TimeSpan.FromSeconds(5));
        // What the page wanted is the case.
        Assert.Equal((202, "{}"), await StatusAsync(world.PostAsync(Ada, $"jobs/{ids[0]}/cancel", new { })));
        Assert.Equal("400 invalid", (await world.PostAsync(Ada, $"jobs/{ids[0]}/cancel", new { more = 1 })).Outcome);

        static async Task<(int, string)> StatusAsync(Task<PageAnswer> request) => ((await request).Status, (await request).Text);
    }

    [Fact]
    public async Task A_page_knows_whether_its_user_may_cancel()
    {
        await using var world = await StartAsync();
        var id = (await world.PostAsync(Ada, "jobs/send", new Note("chairs"))).Json.GetProperty("id").GetGuid();
        async Task<string> SeenAsync(Guid contact)
        {
            var job = (await world.GetAsync(contact, $"jobs/{id}")).Json;
            return $"{job.GetProperty("state").GetString()} {job.GetProperty("can").GetProperty("cancel").GetBoolean()}";
        }

        await Eventually.PassesAsync(async () => Assert.Equal("waiting True", await SeenAsync(Ada)));
        Assert.Equal("waiting False", await SeenAsync(Ben));
        Assert.True(Assert.Single((await world.GetAsync(Ada, "jobs")).Json.GetProperty("items").EnumerateArray()).GetProperty("can").GetProperty("cancel").GetBoolean());
        Assert.Equal("403 denied", (await world.PostAsync(Ben, $"jobs/{id}/cancel", new { })).Outcome);

        Assert.Equal(202, (await world.PostAsync(Ada, $"jobs/{id}/input", new { name = "go", value = new Note("on") })).Status);
        await Eventually.PassesAsync(async () => Assert.Equal("waiting False", await SeenAsync(Ada)));
        var refused = await world.PostAsync(Ada, $"jobs/{id}/cancel", new { }, on: world.Second);
        Assert.Equal(("409 conflict", "too_late"), (refused.Outcome, refused.Json.GetProperty("reason").GetString()));

        Assert.Equal(202, (await world.PostAsync(Ada, $"jobs/{id}/input", new { name = "go", value = new Note("on") })).Status);
        await Eventually.PassesAsync(async () => Assert.Equal("succeeded False", await SeenAsync(Ada)));
    }

    [Fact]
    public async Task A_visitor_follows_only_his_own_job()
    {
        await using var world = await StartAsync();
        var (key, other) = (PageWorld.NewKey(), PageWorld.NewKey());
        var form = new Form("CAS-1", "right");
        var id = (await world.PostAsync(null, "jobs/form", form, key: key)).Json.GetProperty("id").GetGuid();
        // The answer was lost, so the page sends it again.
        Assert.Equal(id, (await world.PostAsync(null, "jobs/form", form, key: key, on: world.Second)).Json.GetProperty("id").GetGuid());
        var second = (await world.PostAsync(null, "jobs/form", form, key: other)).Json.GetProperty("id").GetGuid();
        Assert.NotEqual(id, second);

        await Eventually.PassesAsync(async () => Assert.Equal("waiting", (await world.GetAsync(null, $"jobs/{id}", jobKey: key)).Json.GetProperty("state").GetString()));
        Assert.Equal("403 denied", (await world.GetAsync(null, $"jobs/{id}", jobKey: other)).Outcome);
        Assert.Equal("403 denied", (await world.GetAsync(null, $"jobs/{second}", jobKey: key)).Outcome);
        Assert.Equal("403 denied", (await world.GetAsync(null, $"jobs/{id}", "partners", jobKey: key)).Outcome);
        Assert.Equal("403 denied", (await world.GetAsync(Ada, $"jobs/{id}")).Outcome);
        Assert.Equal(401, (await world.GetAsync(null, $"jobs/{id}")).Status);
        Assert.Equal("403 denied", (await world.PostAsync(null, $"jobs/{id}/input", new { name = "more", value = new Note("x") }, jobKey: other)).Outcome);
        Assert.Equal("403 denied", (await world.PostAsync(null, $"jobs/{id}/cancel", new { }, jobKey: other)).Outcome);

        // The live events in their JSON form.
        var events = await FollowAsync(key, id);
        Assert.Empty(events.Json.GetProperty("refused").EnumerateArray());
        Assert.NotEmpty((await FollowAsync(other, id)).Json.GetProperty("refused").EnumerateArray());
        Assert.Equal("400 invalid", (await FollowAsync(key, id, second)).Outcome);

        // And as a stream, which shows this job until its end and no other one.
        using var response = await world.OpenStreamAsync(key, id);
        using var lines = new StreamReader(await response.Content.ReadAsStreamAsync(JobLab.Token));
        Assert.Equal(202, (await world.PostAsync(null, $"jobs/{second}/input", new { name = "more", value = new Note("other") }, jobKey: other)).Status);
        await Eventually.PassesAsync(async () => Assert.Equal("succeeded", (await world.GetAsync(null, $"jobs/{second}", jobKey: other)).Json.GetProperty("state").GetString()));
        Assert.Equal(202, (await world.PostAsync(null, $"jobs/{id}/input", new { name = "more", value = new Note("thanks") }, jobKey: key)).Status);
        var received = new StringBuilder();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!received.ToString().Contains("succeeded", StringComparison.Ordinal)) received.AppendLine(await lines.ReadLineAsync(limit.Token) ?? throw new EndOfStreamException());
        Assert.Contains($"{id}", received.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain($"{second}", received.ToString(), StringComparison.Ordinal);
        await Eventually.PassesAsync(async () => Assert.Equal("CAS-1 thanks", (await world.GetAsync(null, $"jobs/{id}", jobKey: key)).Json.GetProperty("result").GetProperty("text").GetString()));

        // Nobody can take a key out of the database or the logs.
        foreach (var table in await world.ListAsync("SELECT quote_ident(tablename) FROM pg_tables WHERE schemaname = 'portaqor'"))
            Assert.Equal(0L, await world.QueryAsync<long>($"SELECT count(*) FROM portaqor.{table} t WHERE t::text LIKE '%{key}%' OR t::text LIKE '%{Convert.ToHexStringLower(Encoding.ASCII.GetBytes(key))}%'"));
        Assert.DoesNotContain(key, world.First.Logs.ToString() + world.Second.Logs, StringComparison.Ordinal);

        Task<PageAnswer> FollowAsync(string jobKey, params Guid[] jobs) => world.PostAsync(null, "events", new { jobs }, jobKey: jobKey, change: request => request.Headers.Accept.ParseAdd("application/json"));
    }

    /// <summary>Two instances and what they need.</summary>
    private sealed class World(Product first, Product second, IReadOnlyList<IAsyncDisposable> owned) : IAsyncDisposable
    {
        private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, UseCookies = false });
        private readonly NpgsqlDataSource _database = NpgsqlDataSource.Create(first.Database);

        public Product First => first;

        public Product Second => second;

        public Task<PageAnswer> GetAsync(Guid? contact, string path, string site = "customers", string? jobKey = null, Product? on = null) =>
            SendAsync(HttpMethod.Get, contact, path, null, site, jobKey, null, on, null);

        public Task<PageAnswer> PostAsync(
            Guid? contact, string path, object body, string site = "customers", string? jobKey = null, string? key = null, Product? on = null, Action<HttpRequestMessage>? change = null) =>
            SendAsync(HttpMethod.Post, contact, path, body, site, jobKey, key ?? PageWorld.NewKey(), on, change);

        public async Task<HttpResponseMessage> OpenStreamAsync(string jobKey, Guid job)
        {
            using var request = Create(HttpMethod.Post, null, "events", new { jobs = new[] { job } }, "customers", jobKey, null, null);
            request.Headers.Accept.ParseAdd("text/event-stream");
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, JobLab.Token);
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            return response;
        }

        public async Task<T> QueryAsync<T>(string sql)
        {
            await using var command = _database.CreateCommand(sql);
            return (T)(await command.ExecuteScalarAsync(JobLab.Token))!;
        }

        public async Task<List<string>> ListAsync(string sql)
        {
            await using var command = _database.CreateCommand(sql);
            await using var reader = await command.ExecuteReaderAsync(JobLab.Token);
            var rows = new List<string>();
            while (await reader.ReadAsync(JobLab.Token)) rows.Add(reader.GetString(0));
            return rows;
        }

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            await _database.DisposeAsync();
            await second.DisposeAsync();
            await first.DisposeAsync();
            foreach (var item in owned) await item.DisposeAsync();
        }

        private async Task<PageAnswer> SendAsync(
            HttpMethod method, Guid? contact, string path, object? body, string site, string? jobKey, string? key, Product? on, Action<HttpRequestMessage>? change)
        {
            using var request = Create(method, contact, path, body, site, jobKey, key, on);
            change?.Invoke(request);
            return await PageAnswer.ReadAsync(await _http.SendAsync(request, JobLab.Token));
        }

        private HttpRequestMessage Create(HttpMethod method, Guid? contact, string path, object? body, string site, string? jobKey, string? key, Product? on)
        {
            var portal = first.Sites.Single(known => known.Name == site).Portal;
            var request = new HttpRequestMessage(method, new Uri((on ?? first).Url, $"/v1/{site}/{path}"));
            request.Headers.Add("Origin", portal.Url.GetLeftPart(UriPartial.Authority));
            request.Headers.Add("Portaqor-Client", "1.0.0");
            if (contact is { } id) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", portal.Token(id));
            if (jobKey is not null) request.Headers.Add("Portaqor-Job-Key", jobKey);
            if (key is not null) request.Headers.Add("Idempotency-Key", key);
            if (body is not null) request.Content = body is string text ? new StringContent(text, Encoding.UTF8, "application/json") : JsonContent.Create(body);
            return request;
        }
    }
}
