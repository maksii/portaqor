using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>
/// Jobs that the followers of a record see, and the filters of the own list. Everything is real except Dataverse and the portal. Ada and Ben are editors, Cleo reads
/// the case without that role, and Dan may not read it.
/// </summary>
public sealed class ShownJobTests(PostgresFixture postgres) : IAsyncDisposable
{
    private readonly Guid _ada = Guid.CreateVersion7();
    private readonly Guid _ben = Guid.CreateVersion7();
    private readonly Guid _cleo = Guid.CreateVersion7();
    private readonly Guid _dan = Guid.CreateVersion7();
    private readonly Guid _case = Guid.CreateVersion7();
    private readonly Guid _other = Guid.CreateVersion7();
    private readonly Channel<int> _next = Channel.CreateUnbounded<int>();
    private readonly List<IAsyncDisposable> _owned = [];
    private Guid _editor;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public sealed record CaseInput(Guid CaseId, string Text = "secret input");

    public sealed record Exported(string File);

    [Fact]
    public async Task Another_editor_sees_start_progress_and_end_on_another_instance_and_nothing_else_of_the_job()
    {
        await using var first = await StartAsync();
        await using var second = await first.StartAnotherAsync();
        await EchoWorld.IsReadingAsync(second);
        await using var ben = await OpenAsync(second, _ben, "case");
        await using var cleo = await OpenAsync(second, _cleo, "case");
        await using var dan = await OpenAsync(second, _dan, "case");
        await using var plain = await OpenAsync(second, _cleo, "plain");
        foreach (var stream in new[] { ben, cleo, dan, plain }) await stream.UntilAsync("ready");
        // Who may follow the record but not see its jobs is told nothing about it, and the scope itself is no secret.
        Assert.Equal("""ready {"refused":[],"present":true,"shown":true}""", ben.Events[0].ToString());
        Assert.Equal("""ready {"refused":[],"present":true}""", cleo.Events[0].ToString());
        Assert.Equal("""ready {"refused":[0]}""", dan.Events[0].ToString());
        await ben.ShowsAsync(Lists());

        var job = await StartJobAsync(first, _ada);
        await ben.UntilAsync(() => States(ben).Contains("running"), "the start");
        Report(40);
        await ben.UntilAsync(() => States(ben).Contains("running 40"), "the progress");
        // A second report with the same number is no news for them.
        Report(40);
        Report(80);
        await ben.UntilAsync(() => States(ben).Contains("running 80"), "more progress");
        Report(0);
        await ben.UntilAsync(() => HasEnded(ben), "the end");
        await plain.UntilAsync(() => HasEnded(plain), "the end");

        Assert.Equal(["queued", "running", "running 40", "running 80", "ended 100"], States(ben));
        var progress = Assert.Single(ben.Events, received => received.Data.Contains("\"percent\":40", StringComparison.Ordinal));
        var version = JsonElement.Parse(progress.Data).GetProperty("job").GetProperty("version").GetInt32();
        Assert.Equal(
            $$$"""{"scope":"case","key":"{{{_case}}}","type":"export","job":{"id":"{{{job}}}","state":"running","version":{{{version}}},"percent":40,"startedBy":"{{{_ada}}}"}}""", progress.Data);
        // The other scope does not tell who is there.
        Assert.Equal(States(ben), States(plain));
        Assert.DoesNotContain("startedBy", plain.Raw, StringComparison.Ordinal);
        Assert.DoesNotContain(_ada.ToString("D"), plain.Raw, StringComparison.OrdinalIgnoreCase);
        Assert.Single(cleo.Events);
        foreach (var stream in new[] { ben, cleo, dan, plain }) Assert.DoesNotContain("secret", stream.Raw, StringComparison.Ordinal);
        // Neither is it stored where they read. The contact has its column, by which an erasure finds the event.
        Assert.Equal(10L, await ScalarAsync(first, "SELECT count(*) FROM portaqor.event WHERE kind = 'shown'"));
        Assert.Equal(0L, await ScalarAsync(first, "SELECT count(*) FROM portaqor.event WHERE kind = 'shown' AND (payload - 'state' - 'percent' <> '{}' OR contact_id IS NULL)"));
    }

    [Fact]
    public async Task Starter_opt_out_and_snapshot_limits_are_specific_to_the_job_and_scope()
    {
        _limited = true;
        await using var api = await StartAsync(new() { ["Portaqor:Workers:Roles:0"] = "Api" });
        await using var running = await OpenAsync(api, _ben, "case");
        await running.UntilAsync("shown");
        var first = await StartJobAsync(api, _ada);
        var second = await StartJobAsync(api, _ada);
        await running.UntilAsync(() => States(running).Count == 2, "both starts");
        Assert.DoesNotContain("startedBy", running.Raw, StringComparison.Ordinal);
        var listed = (await PollAsync(api, _ben)).GetProperty("shown").EnumerateArray().Single(list => list.GetProperty("type").GetString() == "export");
        var newest = Assert.Single(listed.GetProperty("jobs").EnumerateArray());
        Assert.Equal(second, newest.GetProperty("id").GetGuid());
        Assert.False(newest.TryGetProperty("startedBy", out _));
        await using var other = await OpenAsync(api, _ben, "plain");
        await other.UntilAsync("shown");
        Assert.Contains(first.ToString("D"), other.Raw, StringComparison.Ordinal);
        Assert.Contains(second.ToString("D"), other.Raw, StringComparison.Ordinal);
    }

    private bool _limited;

    [Fact]
    public async Task A_queued_job_is_found_right_after_the_page_opens_by_stream_and_by_poll()
    {
        await using var api = await StartAsync(new() { ["Portaqor:Workers:Roles:0"] = "Api" });
        // Keep the event reader behind the job list, so the start is guaranteed to follow the list that already has it.
        await using var connection = await api.Services.GetRequiredService<IDatabase>().OpenAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        await using (var command = new NpgsqlCommand("SELECT pg_current_xact_id()", connection, transaction)) await command.ExecuteScalarAsync(Token);
        var job = await StartJobAsync(api, _ada);
        await StartJobAsync(api, _ada, _other);
        await using var ben = await OpenAsync(api, _ben, "case");
        var entry = $$"""{"id":"{{job}}","state":"queued","version":1,"startedBy":"{{_ada}}"}""";
        await ben.ShowsAsync(Lists(entry));
        await transaction.CommitAsync(Token);
        await ben.UntilAsync(() => States(ben).Count > 0, "the queued start");
        Assert.Equal(["queued"], States(ben));
        Assert.Equal(entry, JsonElement.Parse(ben.Events.Last(e => e.Event == "shown").Data).GetProperty("job").GetRawText());

        Assert.Equal(Lists(entry), $$"""shown {"lists":{{(await PollAsync(api, _ben)).GetProperty("shown").GetRawText()}}}""");
        Assert.False((await PollAsync(api, _cleo)).TryGetProperty("shown", out _));
        Assert.False((await PollAsync(api, _dan)).TryGetProperty("shown", out _));

        // A page that comes back at its position gets the list again, because nobody knows what it still has.
        var position = ben.Position;
        await ExecuteAsync(api, "UPDATE portaqor.job SET state = 'cancelled', finished_at = now(), revision = revision + 1");
        await ben.UntilAsync(() => States(ben).LastOrDefault() == "ended", "the end");
        await using var again = await OpenAsync(api, _ben, "case", position);
        await again.UntilAsync(() => again.Events.Any(received => received.Data.Contains("lists", StringComparison.Ordinal)), "the list");
        Assert.Equal(Lists(), Assert.Single(again.Events, received => received.Data.Contains("lists", StringComparison.Ordinal)).ToString());
        Assert.Equal(["ended"], States(again));
        Assert.Equal("""[]""", (await PollAsync(api, _ben)).GetProperty("shown")[0].GetProperty("jobs").GetRawText());
    }

    [Fact]
    public async Task A_job_disappears_when_its_worker_is_gone_and_no_other_one_is_left()
    {
        await using var api = await StartAsync(new() { ["Portaqor:Workers:Roles:0"] = "Api" });
        var job = await StartJobAsync(api, _ada);
        await using var ben = await OpenAsync(api, _ben, "case");
        await ben.UntilAsync("shown");
        // What a worker writes that ends without a word.
        await ExecuteAsync(api, "UPDATE portaqor.job SET state = 'running', attempt = 1, worker_id = gen_random_uuid(), lease_until = now() + interval '3 seconds', percent = 40, revision = 2");
        await ben.UntilAsync(() => States(ben).LastOrDefault() == "running 40", "the start");
        await using var early = await OpenAsync(api, _ben, "case");
        await early.UntilAsync("shown");
        Assert.Contains($"{job}", early.Raw, StringComparison.Ordinal);

        await ben.UntilAsync(() => States(ben).LastOrDefault() == "ended 40", "the loss", TimeSpan.FromSeconds(30));
        await using var late = await OpenAsync(api, _ben, "case");
        await late.UntilAsync("shown");
        Assert.DoesNotContain($"{job}", late.Raw, StringComparison.Ordinal);
        // The job itself only waits for a worker. It is told once, and shown again when one goes on with it.
        Assert.Equal("running", await ScalarAsync(api, "SELECT state FROM portaqor.job"));
        await Task.Delay(TimeSpan.FromSeconds(7), Token);
        Assert.Equal(1, States(ben).Count(state => state == "ended 40"));
        await ExecuteAsync(api, "UPDATE portaqor.job SET lease_until = now() + interval '1 minute'");
        await ben.UntilAsync(() => States(ben).LastOrDefault() == "running 40", "the return", TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_job_that_another_worker_takes_over_is_shown_as_queued_and_goes_on()
    {
        await using var product = await StartAsync();
        await using var ben = await OpenAsync(product, _ben, "case");
        await StartJobAsync(product, _ada);
        await ben.UntilAsync(() => States(ben).Contains("running"), "the start");
        await ExecuteAsync(product, "UPDATE portaqor.job SET worker_id = gen_random_uuid(), lease_until = now() - interval '1 second'");
        await ben.UntilAsync(() => States(ben).Count(state => state == "running") == 2, "the next attempt", TimeSpan.FromSeconds(30));
        Assert.Equal(["queued", "running", "queued", "running"], States(ben));
    }

    [Fact]
    public async Task A_contact_who_loses_the_role_loses_the_jobs_and_keeps_the_scope()
    {
        var time = new FastTime(20);
        await using var product = await StartAsync(time: time);
        await using var ben = await OpenAsync(product, _ben, "case");
        await ben.UntilAsync("shown");
        product.Sites[0].Website.Unassign(_ben, _editor);
        await ben.UntilAsync("end", TimeSpan.FromSeconds(30));
        Assert.Equal("""end {"reason":"permission"}""", ben.Events[^1].ToString());

        await using var again = await OpenAsync(product, _ben, "case");
        await again.UntilAsync("ready");
        Assert.Equal("""ready {"refused":[],"present":true}""", again.Events[0].ToString());
        await EchoWorld.Call(product, new Originator(OriginatorKind.System, Name: "erp"), "customers").Live.ChangedAsync("case", _case, Token);
        await again.ShowsAsync($$"""changed {"scope":"case","key":"{{_case}}"}""");
    }

    [Fact]
    public async Task A_shared_scope_shows_the_job_on_the_other_site_where_its_own_rules_decide()
    {
        await using var product = await StartAsync();
        var partners = product.Sites[1];
        await using var ben = await OpenAsync(product, _ben, "plain", site: "partners");
        await using var dan = await OpenAsync(product, _dan, "plain", site: "partners");
        // This scope does not exist there.
        await using var local = await OpenAsync(product, _ben, "case", site: "partners");
        await ben.UntilAsync("shown");
        foreach (var stream in new[] { dan, local })
        {
            await stream.UntilAsync("ready");
            Assert.Equal("""ready {"refused":[0]}""", stream.Events[0].ToString());
        }

        await StartJobAsync(product, _ada);
        await ben.UntilAsync(() => States(ben).Contains("running"), "the job of the other site");
        Report(0);
        await ben.UntilAsync(() => HasEnded(ben), "the end");
        Assert.Equal("partners", partners.Name);
        foreach (var stream in new[] { dan, local }) Assert.DoesNotContain("shown", stream.Raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_job_of_a_schedule_is_shown_without_a_starter()
    {
        await using var product = await StartAsync();
        await using var ben = await OpenAsync(product, _ben, "case");
        await ben.UntilAsync("shown");
        var work = product.Services.GetRequiredService<WorkUnits>().Begin();
        var control = product.Services.GetRequiredService<IJobControl>();
        await control.PrepareScheduleAsync("nightly", Token);
        control.RunSchedule(work, "nightly");
        await work.CommitAsync(Token);
        await ben.UntilAsync(() => States(ben).Contains("running"), "the job of the schedule");
        Assert.DoesNotContain("startedBy", ben.Raw, StringComparison.Ordinal);
        Assert.Contains("\"type\":\"night\"", ben.Raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_job_that_waits_for_an_answer_is_shown_until_it_is_cancelled()
    {
        await using var product = await StartAsync();
        await using var cleo = await OpenAsync(product, _cleo, "plain");
        await cleo.UntilAsync("shown");
        var job = await StartJobAsync(product, _ada, type: "ask");
        await cleo.UntilAsync(() => States(cleo).LastOrDefault() == "waiting", "the question");
        await using var late = await OpenAsync(product, _cleo, "plain");
        await late.UntilAsync("shown");
        Assert.Contains($"\"id\":\"{job}\",\"state\":\"waiting\"", late.Raw, StringComparison.Ordinal);

        using var client = product.Client(_ada);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/customers/jobs/{job}/cancel") { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var response = await client.SendAsync(request, Token);
        Assert.Equal(202, (int)response.StatusCode);
        await cleo.UntilAsync(() => HasEnded(cleo), "the end");
        Assert.DoesNotContain("answer", cleo.Raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_browser_client_keeps_the_list_of_shown_jobs()
    {
        await using var product = await StartAsync();
        var job = await StartJobAsync(product, _ada);
        await using var page = LivePage.Start(product, _ben, product.Url, scopes: [new { name = "case", key = $"{_case}" }], jobs: []);
        await page.UntilAsync($"[\"shown\",[{{\"id\":\"{job}\",\"type\":\"export\",\"state\":\"running\",\"startedBy\":\"{_ada}\"}}]]");
        Report(40);
        await page.UntilAsync($"[\"shown\",[{{\"id\":\"{job}\",\"type\":\"export\",\"state\":\"running\",\"percent\":40,\"startedBy\":\"{_ada}\"}}]]");
        Report(0);
        await page.UntilAsync("[\"shown\",[]]");
        Assert.DoesNotContain(page.Lines, line => line.StartsWith("[\"error", StringComparison.Ordinal) || line.StartsWith("[\"refused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_own_list_names_the_record_and_takes_filters()
    {
        await using var api = await StartAsync(new() { ["Portaqor:Workers:Roles:0"] = "Api" });
        var here = await StartJobAsync(api, _ada);
        var there = await StartJobAsync(api, _ada, _other);
        var ended = await StartJobAsync(api, _ada);
        var plain = await StartJobAsync(api, _ada, type: "count");
        await StartJobAsync(api, _ben);
        await ExecuteAsync(api, $"UPDATE portaqor.job SET state = 'cancelled', finished_at = now() WHERE id = '{ended}'");

        Assert.Equal([plain, ended, there, here], await ListAsync(""));
        Assert.Equal([ended, there, here], await ListAsync("?type=export"));
        Assert.Equal([ended, here], await ListAsync($"?record=smp_case:{_case}"));
        Assert.Equal([here], await ListAsync($"?type=export&record=smp_case:{_case}&unfinished=true"));
        Assert.Equal([plain, there, here], await ListAsync("?unfinished=true"));
        Assert.Equal([plain, ended, there, here], await ListAsync("?unfinished=false"));
        Assert.Empty(await ListAsync("?type=unknown"));
        Assert.Empty(await ListAsync($"?record=smp_order:{_case}"));

        var (_, state) = await GetAsync($"/{here}");
        Assert.Equal($$"""{"table":"smp_case","id":"{{_case}}"}""", state.GetProperty("record").GetRawText());
        Assert.False((await GetAsync($"/{plain}")).Body.TryGetProperty("record", out _));

        // Nothing else gets into an address, and least of all a token.
        foreach (var (query, field) in new[]
        {
            ("?type=Not%20a%20name", "type"), ("?record=smp_case", "record"), ("?record=smp_case:1", "record"), ("?record=a:b:c", "record"), ("?unfinished=yes", "unfinished"),
            ("?access_token=x", "$"), ("?type=export&token=x", "$"), ("?type=export&type=count", "$"), ("?Type=export", "$"),
        })
        {
            var (status, body) = await GetAsync(query);
            Assert.Equal((400, "invalid"), (status, body.GetProperty("code").GetString()));
            Assert.Equal(field, Assert.Single(body.GetProperty("errors").EnumerateObject()).Name);
        }

        Assert.Equal(400, (await GetAsync($"/{here}?type=export")).Status);

        // A browser of another origin asks first, and that question has the same address.
        using var client = api.Client(_ada);
        using var question = new HttpRequestMessage(HttpMethod.Options, "/v1/customers/jobs?type=export");
        question.Headers.Add("Access-Control-Request-Method", "GET");
        using var answer = await client.SendAsync(question, Token);
        Assert.Equal(204, (int)answer.StatusCode);
        Assert.True(answer.Headers.Contains("Access-Control-Allow-Origin"));

        async Task<List<Guid>> ListAsync(string query)
        {
            var (status, body) = await GetAsync(query);
            Assert.Equal(200, status);
            return [.. body.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid())];
        }

        async Task<(int Status, JsonElement Body)> GetAsync(string path)
        {
            using var http = api.Client(_ada);
            using var response = await http.GetAsync($"/v1/customers/jobs{path}", Token);
            return ((int)response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>(Token));
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in _owned) await owned.DisposeAsync();
    }

    /// <summary>State and percentage of every event about a job.</summary>
    private static List<string> States(PageStream stream) =>
    [
        .. stream.Events.Where(received => received.Event == "shown").Select(received => JsonElement.Parse(received.Data)).Where(data => data.TryGetProperty("job", out _)).Select(data =>
        {
            var job = data.GetProperty("job");
            return job.TryGetProperty("percent", out var percent) ? $"{job.GetProperty("state")} {percent}" : $"{job.GetProperty("state")}";
        }),
    ];

    private static bool HasEnded(PageStream stream) => States(stream) is [.., var last] && last.StartsWith("ended", StringComparison.Ordinal);

    /// <summary>What a page of an editor gets at the start: one list for each job type that the scope shows.</summary>
    private string Lists(string exports = "") =>
        $$"""shown {"lists":[{"scope":"case","key":"{{_case}}","type":"export","jobs":[{{exports}}]},{"scope":"case","key":"{{_case}}","type":"night","jobs":[]}]}""";

    /// <summary>0 ends the job.</summary>
    private void Report(int percent) => _next.Writer.TryWrite(percent);

    private async Task<Product> StartAsync(Dictionary<string, string?>? settings = null, TimeProvider? time = null)
    {
        var dataverse = await new FakeDataverse("main").StartAsync();
        dataverse.Table("smp_Case", table => { }, name: "smp_Title");
        foreach (var contact in new[] { _ada, _ben, _cleo, _dan }) dataverse.Add("contact", contact, new { fullname = "Invented Person" });
        foreach (var id in new[] { _case, _other }) dataverse.Add("smp_case", id, new { smp_title = "Pump" });
        var portals = new[] { await new FakePortal().StartAsync(), await new FakePortal().StartAsync() };
        var sites = portals.Select((portal, index) =>
        {
            var name = index == 0 ? "customers" : "partners";
            var website = dataverse.Site(name, DataModel.Standard);
            var (agent, editor) = (website.Role("Agent"), website.Role("Editor"));
            website.Permission("all cases", "smp_case", Scope.Global, Rights.Read, [agent]);
            foreach (var contact in new[] { _ada, _ben, _cleo }) website.Assign(contact, agent);
            if (index == 0) (_editor, _) = (editor, website.Assign(_ada, editor).Assign(_ben, editor));
            if (time is not null) portal.Time = time;
            return new ProductSite(name, dataverse, website, portal);
        }).ToList();
        _owned.AddRange([dataverse, .. portals]);
        var product = await Product.StartAsync(postgres, Register, new ProductOptions
        {
            Sites = sites, Settings = settings ?? [], Services = services =>
            {
                // The first sweep after a start normally waits for a minute.
                services.AddSingleton(new EngineTimes { SweepAfterConnected = TimeSpan.FromSeconds(1) });
                if (time is not null) services.AddSingleton(time);
            },
        });
        await EchoWorld.IsReadingAsync(product);
        return product;
    }

    private void Register(PortaqorBuilder p)
    {
        p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline()).TrackPresence(includeContactIds: true).OnSites("customers");
        p.Scope("plain").OnRecord("smp_case").Allow(Rule.Baseline()).OnSites("customers").SharedWith("partners");
        p.Job<CaseInput, Exported>("export").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline()).StartableByPages().OnSites("customers")
            .ShownOn("case", Rule.Roles("Editor"), includeStarter: _limited ? false : null, listLimit: _limited ? 1 : 50).ShownOn("plain", Rule.Baseline()).Handle(ExportAsync);
        p.Job<CaseInput, Exported>("night").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Systems()).OnSites("customers")
            .ShownOn("case", Rule.Roles("Editor")).Handle(ExportAsync);
        p.Job<CaseInput, Exported>("count").WithoutRecord("Invented for tests.").Allow(Rule.SignedIn()).StartableByPages().OnSites("customers").Handle(ExportAsync);
        p.Job<CaseInput, Exported>("ask").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline()).StartableByPages().OnSites("customers")
            .Input<Exported>("answer").ShownOn("plain", Rule.Baseline())
            .Handle(async (context, _, cancellationToken) => (await context.WaitForAsync<Exported>("answer", TimeSpan.FromHours(1), cancellationToken)).Value);
        p.Schedule("nightly", "0 3 * * *", "Etc/UTC").OnSites("customers").Starts("night", new CaseInput(_case));
    }

    private async Task<Exported> ExportAsync(JobContext context, CaseInput input, CancellationToken cancellationToken)
    {
        while (await _next.Reader.ReadAsync(cancellationToken) is var percent and not 0)
            await context.ReportAsync(new JobProgress(percent, "secret step", new { secret = input.Text }), cancellationToken);
        return new Exported("secret result");
    }

    private Task<PageStream> OpenAsync(Product product, Guid contact, string scope, string? after = null, string site = "customers") =>
        PageStream.OpenAsync(product.Client(contact, product.Sites.Single(known => known.Name == site)), site, new { scopes = new[] { new { name = scope, key = $"{_case}" } }, after });

    private async Task<JsonElement> PollAsync(Product product, Guid contact)
    {
        using var client = product.Client(contact);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/customers/events") { Content = JsonContent.Create(new { scopes = new[] { new { name = "case", key = $"{_case}" } } }) };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(request, Token);
        Assert.Equal(200, (int)response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    private async Task<Guid> StartJobAsync(Product product, Guid contact, Guid? about = null, string type = "export")
    {
        using var client = product.Client(contact);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/customers/jobs/{type}") { Content = JsonContent.Create(new CaseInput(about ?? _case)) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var response = await client.SendAsync(request, Token);
        var body = await response.Content.ReadAsStringAsync(Token);
        Assert.True((int)response.StatusCode == 202, body);
        return JsonElement.Parse(body).GetProperty("id").GetGuid();
    }

    private static async Task<object?> ScalarAsync(Product product, string sql)
    {
        await using var command = product.Services.GetRequiredService<IDatabase>().Source.CreateCommand(sql);
        return await command.ExecuteScalarAsync(Token);
    }

    /// <summary>With the hint that the real statements send after their commit.</summary>
    private static async Task ExecuteAsync(Product product, string sql)
    {
        await ScalarAsync(product, sql);
        product.Services.GetRequiredService<IChangeSignal>().Ring(Hints.Event);
    }
}
