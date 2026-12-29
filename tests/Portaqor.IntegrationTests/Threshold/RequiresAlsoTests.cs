using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>A call that reads and is meant for people who may change the row. The handler gets no right from the further question.</summary>
public sealed class RequiresAlsoTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.CreateVersion7();
    private static readonly Guid Ben = Guid.CreateVersion7();
    private static readonly Guid OfAda = Guid.CreateVersion7();
    private static readonly Guid OfBen = Guid.CreateVersion7();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static void Register(PortaqorBuilder p)
    {
        p.Operation<CaseInput, Found>("case.options").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline()).ReadOnly().RequiresAlso(Privilege.Write)
            .Handle((_, _, _) => Task.FromResult(new Found(1)));
        p.Operation<CaseInput, Found>("case.sneak").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Reads("smp_title").Allow(Rule.Baseline()).RequiresAlso(Privilege.Write)
            .Handle(async (context, _, token) =>
            {
                await context.Record.UpdateAsync(new { smp_title = "sneaked" }, token);
                return new Found(1);
            });
        // It names nothing that could fail for another reason: only the right itself is missing.
        p.Operation<CaseInput, Found>("case.remove").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline()).RequiresAlso(Privilege.Delete)
            .Handle(async (context, _, token) =>
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => context.Record.DeleteAsync(token));
                return new Found(1);
            });
        p.Operation<None, Found>("case.editable").OnList("smp_case").Reads("smp_title").Allow(Rule.Baseline()).ReadOnly().RequiresAlso(Privilege.Write)
            .Handle(async (context, _, token) => new Found((await context.List.QueryAsync<CaseLine>(FetchQuery.From("smp_case").Select("smp_title"), new PageRequest(), token)).Items.Count));
        p.Job<CaseInput, Found>("case.import").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline()).RequiresAlso(Privilege.Write)
            .StartableByPages().Watch(Rule.Baseline()).Cancel(Rule.Baseline()).Input<Found>("go", Rule.Baseline())
            .Handle(async (context, _, token) => (await context.WaitForAsync<Found>("go", TimeSpan.FromHours(1), token)).Value);
        p.Scope("case.edit").OnRecord("smp_case").Allow(Rule.Baseline()).RequiresAlso(Privilege.Write);
        p.Scope("case.view").OnRecord("smp_case").Allow(Rule.Baseline());
    }

    private static void Prepare(ProductSite site)
    {
        site.Dataverse.Table("smp_Case", table => table.Lookup("smp_ContactId", "contact", "smp_contact_smp_case"), name: "smp_Title");
        site.Dataverse.Add("contact", Ada, new { fullname = "Ada" });
        site.Dataverse.Add("contact", Ben, new { fullname = "Ben" });
        site.Dataverse.Add("smp_case", OfAda, new { smp_title = "Pump", smp_contactid = Ada });
        site.Dataverse.Add("smp_case", OfBen, new { smp_title = "Valve", smp_contactid = Ben });
        var (editor, reader) = (site.Website.Role("Editor"), site.Website.Role("Reader"));
        site.Website.Permission("edit", "smp_case", Scope.Contact, Rights.Read | Rights.Write | Rights.Delete, [editor], "smp_contact_smp_case");
        site.Website.Permission("read", "smp_case", Scope.Global, Rights.Read, [reader]);
        site.Website.Assign(Ada, editor);
        site.Website.Assign(Ben, reader);
    }

    private static void RegisterTyping(PortaqorBuilder p, Func<int> next)
    {
        p.ServerState<Found>("typing", TimeSpan.FromMinutes(1));
        p.Operation<CaseInput, Found>("case.typing").OnRecord("smp_case", input => input.CaseId, Privilege.Read | Privilege.Write)
            .SharesRecordCheck().MaxDecisionAge(TimeSpan.FromMinutes(1)).Allow(Rule.Baseline()).Handle(async (context, _, token) =>
            {
                var value = new Found(next());
                await context.State.SetAsync("typing", context.Record.Id.ToString("D"), "current", value, token);
                return value;
            });
    }

    [Fact]
    public async Task Typing_changes_state_ten_times_with_one_record_check_and_keeps_request_keys()
    {
        var calls = 0;
        await using var product = await Product.StartAsync(postgres, p => RegisterTyping(p, () => Interlocked.Increment(ref calls)), new ProductOptions { Prepare = Prepare });
        await Echo.EchoWorld.IsReadingAsync(product);
        await Product.WaitForChangeListenerAsync(product);
        product.Dataverse.Requests.Clear();
        var page = new PageCall(product.Url, product.Site.Name, product.Site.Portal.Url, product.Site.Portal.Token(Ada), "operations/case.typing", new CaseInput(OfAda));
        var repeat = page with { Key = PageCall.NewKey() };
        for (var i = 1; i <= 10; i++)
        {
            var answer = await (i == 10 ? repeat : page).SendAsync();
            Assert.True(answer.Status == 200, answer.Text);
            Assert.Equal(i, answer.Json.GetProperty("count").GetInt32());
        }

        Assert.Equal(10, (await repeat.SendAsync()).Json.GetProperty("count").GetInt32());
        Assert.Equal(10, calls);
        Assert.Single(product.Dataverse.Requests.For("smp_case"));
        var system = Echo.EchoWorld.Call(product, new Originator(OriginatorKind.System, Name: "erp"), "customers");
        Assert.Equal(10, Assert.Single(await system.State.GetAsync<Found>("typing", OfAda.ToString("D"), Token)).Value.Count);
    }

    [Theory]
    [InlineData("case.typing")]
    [InlineData("case.options")]
    public async Task Connecting_discards_a_pending_record_check_and_reconnecting_revokes_a_warm_grant(string operation)
    {
        var calls = 0;
        await using var product = await Product.StartAsync(postgres, p =>
        {
            Register(p);
            RegisterTyping(p, () => Interlocked.Increment(ref calls));
        }, new ProductOptions { Prepare = Prepare, Without = [typeof(ChangeListener)] });
        await Echo.EchoWorld.IsReadingAsync(product);
        product.Dataverse.Requests.Clear();
        var page = new PageCall(product.Url, product.Site.Name, product.Site.Portal.Url, product.Site.Portal.Token(Ada), $"operations/{operation}", new CaseInput(OfAda));
        var signal = product.Services.GetRequiredService<ChangeSignal>();

        // The listener may first connect while the record check is already in flight.
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        product.Dataverse.Faults.Add(Fault.Until(release.Task), request => request.Table == "smp_case" && sent.TrySetResult(), 1);
        var pending = page.SendAsync();
        try
        {
            await sent.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            signal.SetConnected(true);
            await Product.WaitForChangeListenerAsync(product);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(200, (await pending).Status);
        Assert.Equal(2, product.Dataverse.Requests.For("smp_case").Count);
        Assert.Equal(200, (await page.SendAsync()).Status);
        Assert.Equal(2, product.Dataverse.Requests.For("smp_case").Count);

        // A change during a disconnect has no hint. The next connection must revoke the earlier answer.
        signal.SetConnected(false);
        product.Dataverse.Update("smp_case", OfAda, new { smp_contactid = Ben });
        signal.SetConnected(true);
        await Product.WaitForChangeListenerAsync(product);
        Assert.Equal("403 denied", (await page.SendAsync()).Outcome);
        Assert.Equal(3, product.Dataverse.Requests.For("smp_case").Count);
        if (operation == "case.typing") Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_contact_who_may_only_read_is_refused_and_the_handler_can_write_nothing()
    {
        await using var product = await Product.StartAsync(postgres, Register, new ProductOptions { Prepare = Prepare });

        // As the client sends a read-only operation: without a key.
        Task<PageAnswer> RunAsync(Guid contact, string operation, object input, bool withKey = false) =>
            new PageCall(product.Url, product.Site.Name, product.Site.Portal.Url, product.Site.Portal.Token(contact), $"operations/{operation}", input)
            {
                Change = request => { if (!withKey) request.Headers.Remove("Idempotency-Key"); },
            }.SendAsync();

        Assert.Equal(200, (await RunAsync(Ada, "case.options", new { caseId = OfAda })).Status);
        Assert.Equal((403, "denied"), Of(await RunAsync(Ben, "case.options", new { caseId = OfBen })));
        Assert.Equal((403, "denied"), Of(await RunAsync(Ada, "case.options", new { caseId = OfBen })));

        // The list holds the rows that the contact may change, not those that it sees.
        Assert.Equal(1, (await RunAsync(Ada, "case.editable", new { })).Json.GetProperty("count").GetInt32());
        var none = await RunAsync(Ben, "case.editable", new { });
        Assert.True(none.Status == 403 || none.Json.GetProperty("count").GetInt32() == 0, $"{none.Status}");

        Assert.NotEqual(200, (await RunAsync(Ada, "case.sneak", new { caseId = OfAda }, withKey: true)).Status);
        var remove = await RunAsync(Ada, "case.remove", new { caseId = OfAda }, withKey: true);
        Assert.True(remove.Status == 200, remove.Text);
        Assert.Equal((403, "denied"), Of(await RunAsync(Ben, "case.remove", new { caseId = OfBen }, withKey: true)));
        Assert.DoesNotContain(product.Dataverse.Requests.Writes, write => write.Table == "smp_case");

        static (int, string?) Of(PageAnswer answer) => (answer.Status, answer.Json.GetProperty("code").GetString());
    }

    /// <summary>Ben sees the case of Ada, but may not change it.</summary>
    [Fact]
    public async Task A_job_for_editors_is_closed_to_a_reader_in_every_way()
    {
        await using var product = await Product.StartAsync(postgres, Register, new ProductOptions { Prepare = Prepare });
        Task<PageAnswer> PostAsync(Guid contact, string path, object input) =>
            new PageCall(product.Url, product.Site.Name, product.Site.Portal.Url, product.Site.Portal.Token(contact), path, input).SendAsync();
        async Task<HttpStatusCode> ReadAsync(Guid contact, string job)
        {
            using var client = product.Client(contact);
            using var response = await client.GetAsync(new Uri($"/v1/customers/jobs/{job}", UriKind.Relative), Token);
            return response.StatusCode;
        }

        Assert.Equal(403, (await PostAsync(Ben, "jobs/case.import", new { caseId = OfAda })).Status);
        var started = await PostAsync(Ada, "jobs/case.import", new { caseId = OfAda });
        Assert.True(started.Status == 202, started.Text);
        var id = started.Json.GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.OK, await ReadAsync(Ada, id));
        int[] refused = [403, 404];
        Assert.Contains((int)await ReadAsync(Ben, id), refused);
        var input = new { name = "go", value = new { count = 7 } };
        Assert.Contains((await PostAsync(Ben, $"jobs/{id}/input", input)).Status, refused);
        Assert.Contains((await PostAsync(Ben, $"jobs/{id}/cancel", new { })).Status, refused);
        var sent = await PostAsync(Ada, $"jobs/{id}/input", input);
        Assert.True(sent.Status is >= 200 and < 300, sent.Text);
    }

    [Fact]
    public async Task A_scope_for_editors_refuses_a_reader_and_check_names_the_further_right()
    {
        await using var product = await Product.StartAsync(postgres, Register, new ProductOptions { Prepare = Prepare });
        await Echo.EchoWorld.IsReadingAsync(product);
        foreach (var (contact, row, refused) in new[] { (Ada, OfAda, "[]"), (Ben, OfBen, "[0]") })
        {
            var key = row.ToString("D");
            await using var stream = await Echo.PageStream.OpenAsync(product.Client(contact), "customers", new { scopes = new object[] { new { name = "case.edit", key }, new { name = "case.view", key } } });
            await stream.UntilAsync("ready");
            Assert.Equal($$"""{"refused":{{refused}}}""", stream.Events[0].Data);

            // Behind a proxy that holds streams back the page asks again and again.
            using var client = product.Client(contact);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            using var poll = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(client, "/v1/customers/events", new { scopes = new object[] { new { name = "case.edit", key } } }, Token);
            Assert.Equal(refused, System.Text.Json.JsonElement.Parse(await poll.Content.ReadAsStringAsync(Token)).GetProperty("refused").GetRawText());
        }

        var (_, output) = await product.RunAsync("check");
        Assert.Contains("operation case.options also requires Write on the row of 'smp_case'", output, StringComparison.Ordinal);
        Assert.Contains("scope case.edit also requires Write", output, StringComparison.Ordinal);
        Assert.DoesNotContain("scope case.view also", output, StringComparison.Ordinal);
    }

    public sealed record CaseInput(Guid CaseId);

    public sealed record Found(int Count);

    public sealed record CaseLine(string? Smp_title);
}
