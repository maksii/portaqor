using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.IntegrationTests.Echo;
using Portaqor.IntegrationTests.Admin;
using Portaqor.TestKit;
using Portaqor.Traverse;
using static Portaqor.IntegrationTests.EndToEnd.DeskWorld;

namespace Portaqor.IntegrationTests.EndToEnd;

/// <summary>
/// The most important flows with everything that is real or close to it: the portals and Dataverse of the sample environment, their tokens, the browser client
/// run by Node, PostgreSQL and two instances.
/// </summary>
[Collection(MirageGroup.Name)]
public sealed class MirageFlowTests(PostgresFixture postgres, MirageFixture mirage) : IAsyncLifetime
{
    private readonly List<IAsyncDisposable> _owned = [];
    private readonly List<Product> _instances = [];
    private readonly TelemetryRecorder _telemetry = new();
    private MirageEnvironment _environment = null!;
    private FakeService _erp = null!;
    private FakeReceiver _receiver = null!;
    private Product _product = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _environment = await mirage.EnvironmentAsync();
        // The flows count rows. Another class can have left some behind.
        await _environment.ResetAsync();
        _owned.Add(_erp = await FakeService.StartAsync());
        _erp.ApiKey = ("x-api-key", ErpKey);
        _owned.Add(_receiver = await FakeReceiver.StartAsync());
    }

    /// <summary>As in <see cref="DeskWorld"/>, every flow ends with a search for tokens, secrets and names.</summary>
    public async ValueTask DisposeAsync()
    {
        foreach (var owned in Enumerable.Reverse(_owned)) await owned.DisposeAsync();
        await _environment.ResetAsync();
        _telemetry.Dispose();
        IReadOnlyList<string> marks = [.. Leaks.Secrets, .. Leaks.People];
        Leaks.AssertNone("log", string.Join('\n', _instances.Select(instance => instance.Logs.ToString())), marks);
        Leaks.AssertNone("telemetry", _telemetry.ToString(), marks);
    }

    /// <summary>
    /// <c>suppliers</c> has enhanced authorization, so it runs both as the application, which reads the stored filters of the contact's roles, and as
    /// the user of the contact. The pages comment on a case, which is a permission below a parent in both.
    /// </summary>
    [Theory]
    [InlineData("customers", "ada", "bram", 1, 4, null)]
    [InlineData("suppliers", "jonas", "kaia", 9, 10, null)]
    [InlineData("suppliers", "jonas", "kaia", 9, 10, "PortalUser")]
    public async Task The_same_pages_work_on_both_kinds_of_portals(string portal, string editor, string reader, int shared, int foreign, string? actAs)
    {
        await StartAsync(suppliers: actAs);
        var (id, scopes) = (Case(shared), new object[] { new { name = "case", key = Case(shared) } });
        if (portal == "suppliers") await _environment.MapUserAsync(reader, portal);
        await using var page = await OpenAsync(editor, portal, scopes);
        await using var other = await OpenAsync(reader, portal, scopes, await AnotherAsync());

        Assert.Contains($"C-{1000 + shared}", (await page.CallAsync("run", "case.list", new { })).GetProperty("items").EnumerateArray().Select(item => item.GetProperty("smp_number").GetString()));
        Assert.Equal("denied", await page.RefusalAsync("run", "case.read", new { id = Case(foreign) }));

        // The other page hears of a change and reads it. The first one cannot change the old version any more.
        var version = (await page.CallAsync("run", "case.read", new { id })).GetProperty("@version").GetString();
        await page.CallAsync("run", "case.update", new { caseId = id, title = "Changed on the page", description = "", version });
        await other.UntilAsync($"""["changed","{id}"]""");
        Assert.Equal("Changed on the page", (await other.CallAsync("run", "case.read", new { id })).GetProperty("smp_title").GetString());
        Assert.Equal("conflict", await page.RefusalAsync("run", "case.update", new { caseId = id, title = "Too late", description = "", version }));

        var note = new { name = "page.txt", text = "Invented content" };
        // A comment and who is typing.
        await page.CallAsync("run", "case.comment", new { caseId = id, text = "Said on the page" });
        await other.UntilAsync(() => other.Lines.Any(line => line.StartsWith("""["message","comment",""", StringComparison.Ordinal)), "comment");
        var comment = (await page.CallAsync("run", "case.comments", new { caseId = id })).GetProperty("items").EnumerateArray().Last();
        Assert.Equal(("Said on the page", true), (comment.GetProperty("smp_text").GetString(), comment.GetProperty("mine").GetBoolean()));
        await page.CallAsync("run", "case.typing", new { caseId = id, isTyping = true });
        await other.UntilAsync("""["state","typing"]""");

        // A file.
        var uploaded = await page.CallAsync("run", "case.files.upload", new { recordId = id }, note);
        var file = new { recordId = id, fileId = uploaded.GetProperty("id").GetGuid() };
        Assert.Equal("""{"name":"page.txt","text":"Invented content"}""", (await page.CallAsync("download", "case.files.download", file)).GetRawText());
        await page.CallAsync("run", "case.files.delete", file);
        Assert.Equal("denied", await page.RefusalAsync("download", "case.files.download", file));

        // The new row says who asked, on both kinds of portals.
        var created = (await page.CallAsync("run", "case.create", new { title = "Created on the page", description = "" })).GetProperty("id").GetGuid();
        var row = await RowAsync($"smp_cases({created})?$select=smp_title,_smp_requestedbyid_value,_smp_contactid_value");
        var contact = _environment.Main.Contacts[editor];
        Assert.Equal((contact, contact), ((Guid)row["_smp_requestedbyid_value"]!, (Guid)row["_smp_contactid_value"]!));
    }

    [Fact]
    public async Task An_import_is_approved_on_another_page_and_leaves_nothing_behind()
    {
        await StartAsync();
        await using var page = await OpenAsync("ada", "customers", []);
        await using var approver = await OpenAsync("bram", "customers", [], await AnotherAsync());
        var lines = string.Join('\n', Enumerable.Range(1, 12).Select(number => $"SO-{7000 + number};{number}.25"));

        var import = new { accountId = North, dryRun = false };
        var job = (await page.CallAsync("startJob", "orders.import", import, new { name = "orders.csv", text = lines })).ToString();
        await page.UntilAsync("""["job","waiting",null,null]""");
        Assert.Equal("denied", await page.RefusalAsync("sendInput", job, "approval", new { accepted = true }));
        await approver.CallAsync("sendInput", job, "approval", new { accepted = true });
        await page.UntilAsync("""["job","succeeded",100,{"imported":12,"rejected":0}]""", TimeSpan.FromSeconds(30));

        var orders = await RowAsync("smp_orders?$select=smp_number,smp_total&$filter=startswith(smp_number,'SO-70')");
        Assert.Equal(12, orders["value"]!.AsArray().Count);
        Assert.Equal(2, _erp.Effects);

        var second = (await page.CallAsync("startJob", "orders.import", import, new { name = "orders.csv", text = lines })).ToString();
        await Eventually.PassesAsync(async () => Assert.Equal("waiting", (await page.CallAsync("state", second)).GetProperty("state").GetString()));
        await page.CallAsync("cancel", second);
        await page.UntilAsync("""["job","cancelled",null,null]""");

        // No file stays in PostgreSQL, and none came into Dataverse.
        await using var source = NpgsqlDataSource.Create(_product.Database);
        await using var count = source.CreateCommand("SELECT count(*) FROM portaqor.temporary_file");
        await Eventually.PassesAsync(async () => Assert.Equal(0L, await count.ExecuteScalarAsync(Token)));
        Assert.Empty((await RowAsync("annotations?$select=filename&$filter=filename eq 'orders.csv'"))["value"]!.AsArray());
    }

    [Fact]
    public async Task A_change_in_Dataverse_reaches_the_allowed_page_and_a_lost_role_counts_at_once()
    {
        await StartAsync();
        await _environment.AddSampleWebhooksAsync(_product.Url);
        object[] scopes = [new { name = "case", key = Case(2) }, new { name = "case", key = Case(4) }];
        await using var bram = await OpenAsync("bram", "customers", scopes);
        await using var cleo = await OpenAsync("cleo", "customers", scopes);
        await bram.UntilAsync($$"""["refused",[{"name":"case","key":"{{Case(4)}}"}]]""");

        using var client = _environment.Client();
        using (var changed = await client.PatchAsJsonAsync($"smp_cases({Case(2)})", new { smp_title = "Changed by staff" }, Token)) changed.EnsureSuccessStatusCode();

        await bram.UntilAsync($"""["changed","{Case(2)}"]""", TimeSpan.FromSeconds(30));
        Assert.Equal("Changed by staff", (await bram.CallAsync("run", "case.read", new { id = Case(2) })).GetProperty("smp_title").GetString());

        // Ada's case, which he reads because of his role. The webhook about roles is there long before the minute is over.
        Assert.Equal("C-1001", (await bram.CallAsync("run", "case.read", new { id = Case(1) })).GetProperty("smp_number").GetString());
        await _environment.RevokeAsync("bram", "customers", "Case Reader");
        await Eventually.PassesAsync(async () => Assert.Equal("denied", await bram.RefusalAsync("run", "case.read", new { id = Case(1) })), TimeSpan.FromSeconds(20));
        Assert.DoesNotContain(cleo.Lines, line => line.StartsWith("""["changed",""", StringComparison.Ordinal));
    }

    /// <summary>No webhook tells Portaqor, and time runs ten times faster for it, so a minute is over after six seconds.</summary>
    [Fact]
    public async Task A_lost_role_ends_calls_streams_and_running_jobs_within_a_minute()
    {
        const int Faster = 10;
        await StartAsync(Faster);
        await using var bram = await OpenAsync("bram", "customers", []);
        await using var page = await OpenAsync("ada", "customers", [new { name = "case", key = Case(2) }]);
        var hold = new TaskCompletionSource();
        _erp.Script.Always(Reply.Until(hold.Task));
        var job = (await page.CallAsync("startJob", "orders.import", new { accountId = North, dryRun = false }, new { name = "orders.csv", text = "SO-7001;1.25" })).ToString();
        await page.UntilAsync("""["job","waiting",null,null]""");
        await bram.CallAsync("sendInput", job, "approval", new { accepted = true });
        await Eventually.TrueAsync(() => _erp.Requests.Count == 1);
        Assert.Equal(JsonValueKind.Object, (await page.CallAsync("run", "case.read", new { id = Case(2) })).ValueKind);

        await _environment.RevokeAsync("ada", "customers", "Case Manager");
        await _environment.RevokeAsync("ada", "customers", "Order Desk");
        var clock = Stopwatch.StartNew();
        await using var source = NpgsqlDataSource.Create(_product.Database);
        await using var state = source.CreateCommand("SELECT state FROM portaqor.job WHERE job_type = 'orders.import'");
        var ends = await Task.WhenAll(
            EndAsync(async () => Assert.Equal("denied", await page.RefusalAsync("run", "case.read", new { id = Case(2) }))),
            EndAsync(() =>
            {
                Assert.Contains(page.Lines, line => line.StartsWith("""["refused",""", StringComparison.Ordinal) && line.Contains($"{Case(2)}", StringComparison.Ordinal));
                return Task.CompletedTask;
            }),
            EndAsync(async () => Assert.Equal("denied", await state.ExecuteScalarAsync(Token))));
        hold.SetResult();

        // A second for what is not measured by the clock of the product: the simulator and Node.
        Assert.All(ends, end => Assert.InRange(end, TimeSpan.Zero, TimeSpan.FromSeconds((60.0 / Faster) + 1)));

        async Task<TimeSpan> EndAsync(Func<Task> hasEnded)
        {
            await Eventually.PassesAsync(hasEnded);
            return clock.Elapsed;
        }
    }

    /// <summary>The person <c>twin</c> of the second environment has the contact ID of Ada.</summary>
    [Fact]
    public async Task The_twin_in_another_environment_shares_nothing_with_Ada()
    {
        await StartAsync();
        Assert.Equal(_environment.Main.Contacts["ada"], _environment.Organizations["second"].Contacts["twin"]);
        object[] scopes = [new { name = "case", key = Case(1) }, new { name = "case", key = Case(103) }];
        await using var ada = await OpenAsync("ada", "customers", scopes);
        await using var twin = await OpenAsync("twin", "field", scopes);

        Assert.Equal(["C-1103"], await NumbersAsync(twin));
        Assert.Contains("C-1001", await NumbersAsync(ada));
        Assert.Equal("denied", await twin.RefusalAsync("run", "case.read", new { id = Case(1) }));
        await ada.CallAsync("run", "case.comment", new { caseId = Case(1), text = "Only here" });
        await ada.UntilAsync(() => ada.Lines.Any(line => line.StartsWith("""["message",""", StringComparison.Ordinal)), "message");
        Assert.DoesNotContain(twin.Lines, line => line.StartsWith("""["message",""", StringComparison.Ordinal));

        // A real token of one portal on the other one.
        using var client = await new MirageSites(_environment).ClientAsync(_product, "ada", "customers");
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Add("Origin", _environment.Portal("field").Origin.GetLeftPart(UriPartial.Authority));
        using var refused = await client.PostAsJsonAsync("/v1/field/operations/case.list", new { }, Token);
        Assert.Equal(401, (int)refused.StatusCode);

        static async Task<List<string?>> NumbersAsync(LivePage page) =>
            [.. (await page.CallAsync("run", "case.list", new { })).GetProperty("items").EnumerateArray().Select(item => item.GetProperty("smp_number").GetString())];
    }

    /// <remarks><c>suppliers</c>: what that site acts as, or null for the default.</remarks>
    private async Task StartAsync(int faster = 1, string? suppliers = null)
    {
        var settings = Systems(_erp, _receiver);
        if (suppliers is not null) settings["Portaqor:Sites:suppliers:ActAs"] = suppliers;
        _product = await Product.StartAsync(postgres, p => ServiceDesk.Register(p, "customers"), new ProductOptions
        {
            Mirage = new MirageSites(_environment, "customers", "suppliers", "field"),
            Settings = settings,
            Services = services =>
            {
                services.AddSingleton(new EngineTimes { CheckAccessEvery = TimeSpan.FromSeconds(1) });
                if (faster > 1) services.AddSingleton<TimeProvider>(new FastTime(faster));
            },
        });
        _owned.Add(_product);
        _instances.Add(_product);
    }

    private async Task<Product> AnotherAsync()
    {
        var another = await _product.StartAnotherAsync();
        _owned.Add(another);
        _instances.Add(another);
        return another;
    }

    /// <summary>A page of a contact who has signed in on the portal.</summary>
    private async Task<LivePage> OpenAsync(string contact, string portal, object[] scopes, Product? on = null)
    {
        var site = _environment.Portal(portal);
        var page = LivePage.Start(new LivePageSettings((on ?? _product).Url, portal, site.Origin, site.ClientId, await _environment.SignInAsync(contact, portal))
        {
            Scopes = scopes, Information = { ["page"] = "/cases" },
        });
        if (scopes.Length > 0) await page.UntilAsync("""["ready"]""", TimeSpan.FromSeconds(30));
        return page;
    }

    private async Task<JsonObject> RowAsync(string address)
    {
        using var client = _environment.Client();
        return (await client.GetFromJsonAsync<JsonObject>(address, Token))!;
    }
}
