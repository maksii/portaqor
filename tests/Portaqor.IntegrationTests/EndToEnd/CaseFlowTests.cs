using System.Text;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.EndToEnd.DeskWorld;

namespace Portaqor.IntegrationTests.EndToEnd;

/// <summary>What contacts and visitors do with cases, from the request of the page to the row in Dataverse.</summary>
public sealed class CaseFlowTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_contact_lists_reads_creates_changes_and_deletes()
    {
        await using var world = await StartAsync(postgres);
        for (var number = 0; number < 60; number++) world.Dataverse.Add("smp_case", new { smp_title = $"Old case {number}", smp_number = $"C-{2000 + number}", smp_accountid = North });

        List<string> numbers = [];
        string? page = null;
        do
        {
            var list = await world.RunAsync(Ada, "case.list", new { page });
            Assert.True(list.Status == 200, list.Text);
            var items = list.Json.GetProperty("items").EnumerateArray().ToList();
            Assert.InRange(items.Count, 1, 25);
            numbers.AddRange(items.Select(item => item.GetProperty("smp_number").GetString()!));
            page = list.Json.TryGetProperty("nextToken", out var next) ? next.GetString() : null;
        }
        while (page is not null);
        // Her own case, that of Bram in the same account and the old ones, but not the one of Cleo.
        Assert.Equal(["C-1001", "C-1002", .. Enumerable.Range(2000, 60).Select(number => $"C-{number}")], numbers);
        var found = Assert.Single((await world.RunAsync(Ada, "case.list", new { search = "valve" })).Json.GetProperty("items").EnumerateArray());
        Assert.Equal(OfBram, found.GetProperty("smp_caseid").GetGuid());

        var created = await world.RunAsync(Ada, "case.create", new { title = "Noisy fan", description = "Since Monday" });
        Assert.True(created.Status == 200, created.Text);
        var id = created.Json.GetProperty("id").GetGuid();
        var row = world.Dataverse.Find("smp_case", id)!;
        Assert.Equal((Ada, "Noisy fan"), (((Reference)row["smp_requestedbyid"]!).Id, row["smp_title"]));

        var read = await world.RunAsync(Ada, "case.read", new { id });
        Assert.Equal("Since Monday", read.Json.GetProperty("smp_description").GetString());
        Assert.Equal("Active", read.Json.GetProperty("statuscode@label").GetString());
        var version = read.Json.GetProperty("@version").GetString()!;
        Assert.Equal("200", (await world.RunAsync(Ada, "case.update", new { caseId = id, title = "Noisy fan", description = "Worse now", version })).Outcome);
        Assert.Equal("409 conflict", (await world.RunAsync(Ada, "case.update", new { caseId = id, title = "Lost change", description = "", version })).Outcome);
        Assert.Equal("Worse now", world.Dataverse.Find("smp_case", id)!["smp_description"]);
        Assert.Equal(Ada, ((Reference)world.Dataverse.Find("smp_case", id)!["smp_lastchangedbyid"]!).Id);

        // Her role lets her delete the cases of the account. For her own ones the portal gives no Delete.
        Assert.Equal("403 denied", (await world.RunAsync(Ada, "case.delete", new { caseId = id })).Outcome);
        var deleted = await world.RunAsync(Ada, "case.delete", new { caseId = OfBram });
        Assert.True(deleted.Status == 200, deleted.Text);
        Assert.Null(world.Dataverse.Find("smp_case", OfBram));
        Assert.Equal("403 denied", (await world.RunAsync(Ada, "case.read", new { id = OfBram })).Outcome);

        // Every change is in the audit, with the contact and what he did.
        Assert.Equal(
            "case.create succeeded, case.delete succeeded, case.update succeeded",
            await world.ScalarAsync<string>(
                "SELECT string_agg(DISTINCT replace(operation, 'operation ', '') || ' ' || outcome, ', ') FROM portaqor.audit_entry WHERE contact_id = $1 AND outcome = 'succeeded'", Ada));
    }

    [Fact]
    public async Task A_foreign_case_cannot_be_reached_in_any_way()
    {
        await using var world = await StartAsync(postgres);
        var version = (await world.RunAsync(Cleo, "case.read", new { id = OfCleo })).Json.GetProperty("@version").GetString()!;
        world.Dataverse.Requests.Clear();
        foreach (var (operation, input) in new (string, object)[]
        {
            ("case.read", new { id = OfCleo }), ("case.update", new { caseId = OfCleo, title = "x", description = "x", version }), ("case.delete", new { caseId = OfCleo }),
            ("case.comment", new { caseId = OfCleo, text = "x" }), ("case.typing", new { caseId = OfCleo }), ("case.files.list", new { recordId = OfCleo }),
        })
        {
            var answer = await world.RunAsync(Ada, operation, input);
            Assert.True(answer.Outcome == "403 denied", $"{operation}: {answer.Text}");
            // The same as for a case that does not exist, so nobody can look for numbers.
            Assert.DoesNotContain("Broken window", answer.Text, StringComparison.Ordinal);
        }

        Assert.Empty((await world.RunAsync(Ada, "case.comments", new { caseId = OfCleo })).Json.GetProperty("items").EnumerateArray());
        // A job on the account of somebody else does not start.
        var job = await world.SendAsync(Ada, "jobs/orders.import", new { accountId = South, dryRun = true }, PageCall.NewKey(), ("orders.csv", "SO-1;1"u8.ToArray()), "customers", world.First.Url);
        Assert.True(job.Outcome == "403 denied", job.Text);
        Assert.Equal(0L, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
        // Bram may read the case of Ada and nothing more.
        Assert.Equal("200", (await world.RunAsync(Bram, "case.read", new { id = OfAda })).Outcome);
        Assert.Equal("403 denied", (await world.RunAsync(Bram, "case.delete", new { caseId = OfAda })).Outcome);
        Assert.Empty(world.Dataverse.Requests.Writes);
    }

    [Fact]
    public async Task A_double_click_on_two_instances_creates_one_case()
    {
        await using var world = await StartAsync(postgres);
        var second = await world.AddInstanceAsync();
        var key = PageCall.NewKey();
        var input = new { title = "Clicked twice", description = "" };

        var both = await Task.WhenAll(world.RunAsync(Ada, "case.create", input, key), world.RunAsync(Ada, "case.create", input, key, on: second));
        var again = await world.RunAsync(Ada, "case.create", input, key, on: second);

        Assert.Contains(both, answer => answer.Outcome == "200");
        Assert.All(both, answer => Assert.True(answer.Outcome is "200" or "409 in_progress", answer.Text));
        var id = Assert.Single(world.Dataverse.Rows("smp_case"), row => (string?)row["smp_title"] == "Clicked twice").Id;
        Assert.Equal(id, again.Json.GetProperty("id").GetGuid());
        Assert.Equal("422 key_reused", (await world.RunAsync(Ada, "case.create", new { title = "Something else", description = "" }, key)).Outcome);
    }

    [Fact]
    public async Task A_visitor_asks_for_his_case_within_the_limits()
    {
        await using var world = await StartAsync(postgres, new DeskOptions { Settings = { ["Portaqor:Limits:FailedPublicCall"] = "00:00:00.050" } });
        var second = await world.AddInstanceAsync();

        var answer = await AskAsync("C-1001", "90101");
        Assert.Equal(("Pump does not start", "Active"), (answer.Json.GetProperty("smp_title").GetString(), answer.Json.GetProperty("statuscode@label").GetString()));
        Assert.DoesNotContain("INTERNAL", answer.Text, StringComparison.Ordinal);
        Assert.Equal("403 denied", (await AskAsync("C-1001", "00000")).Outcome);
        Assert.Equal("403 denied", (await AskAsync("C-9999", "90101")).Outcome);
        Assert.Equal("403 denied", (await AskAsync("C-1001", "90101", "robot")).Outcome);

        // As a job, which only his key opens.
        var key = PageCall.NewKey();
        var job = await world.StartJobAsync(null, "case.report", new { caseNumber = "C-1001", postcode = "90101", captcha = "person" }, key);
        await Eventually.PassesAsync(async () =>
        {
            var report = await ReadJobAsync(key);
            Assert.True(report.Status == 200 && report.Json.GetProperty("state").GetString() == "succeeded", report.Text);
            Assert.Equal("Pump does not start", report.Json.GetProperty("result").GetProperty("smp_title").GetString());
        });
        Assert.Equal("403 denied", (await ReadJobAsync(PageCall.NewKey())).Outcome);

        // Five questions about one case in an hour, whichever instance answers. Three were asked, and the job has its own count.
        List<string> outcomes = [];
        for (var i = 0; i < 4; i++) outcomes.Add((await AskAsync(i % 2 == 0 ? "C-1001" : "c-1001", "90101", on: i % 2 == 0 ? second : null)).Outcome);
        Assert.Equal(["200", "200", "429 limited", "429 limited"], outcomes);
        Assert.Equal("200", (await AskAsync("C-1002", "90102")).Outcome);

        async Task<PageAnswer> AskAsync(string caseNumber, string postcode, string captcha = "person", Product? on = null) =>
            await world.RunAsync(null, "case.status", new { caseNumber, postcode, captcha }, on: on);

        async Task<PageAnswer> ReadJobAsync(string jobKey)
        {
            using var client = world.Client(null);
            client.DefaultRequestHeaders.Add("Portaqor-Job-Key", jobKey);
            return await PageAnswer.ReadAsync(await client.GetAsync(new Uri($"/v1/customers/jobs/{job}", UriKind.Relative), Token));
        }
    }

    [Fact]
    public async Task A_file_goes_to_the_case_and_comes_back()
    {
        await using var world = await StartAsync(postgres);
        var content = Encoding.UTF8.GetBytes("Invented report about a pump");

        var uploaded = await world.RunAsync(Ada, "case.files.upload", new { recordId = OfAda }, file: ("report.txt", content));
        Assert.True(uploaded.Status == 200, uploaded.Text);
        var file = new { recordId = OfAda, fileId = uploaded.Json.GetProperty("id").GetGuid() };
        Assert.Equal("report.txt", Assert.Single((await world.RunAsync(Ada, "case.files.list", new { recordId = OfAda })).Json.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
        var download = await world.RunAsync(Ada, "case.files.download", file);
        Assert.Equal(content, download.Content);
        Assert.Equal("attachment", download.ContentHeaders.ContentDisposition?.DispositionType);

        Assert.Equal("415 wrong_type", (await world.RunAsync(Ada, "case.files.upload", new { recordId = OfAda }, file: ("report.exe", content))).Outcome);
        foreach (var action in (string[])["download", "delete"]) Assert.Equal("403 denied", (await world.RunAsync(Cleo, $"case.files.{action}", file)).Outcome);

        Assert.Equal(200, (await world.RunAsync(Ada, "case.files.delete", file)).Status);
        Assert.Empty(world.Dataverse.Rows("annotation"));
        // Portaqor keeps nothing of it.
        Assert.Equal(0, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.temporary_file"));
    }

    [Fact]
    public async Task An_operation_asks_the_erp_system()
    {
        await using var world = await StartAsync(postgres);
        world.Erp.On("GET", "/prices/SO-1001", _ => new System.Text.Json.Nodes.JsonObject { ["amount"] = 99.5m });

        Assert.Equal("99.5", (await world.RunAsync(Ada, "order.price", new { orderId = FirstOrder })).Json.GetProperty("amount").GetRawText());
        Assert.Equal("403 denied", (await world.RunAsync(Cleo, "order.price", new { orderId = FirstOrder })).Outcome);
        Assert.Single(world.Erp.Requests);

        // An error of the system is one for the handler, which here does not expect it. A system that is overloaded is a reason to come back later.
        foreach (var (status, outcome) in new[] { (500, "500 failed"), (503, "503 unavailable") })
        {
            var before = world.Erp.Requests.Count;
            world.Erp.Script.Clear();
            world.Erp.Script.Always(Reply.Status(status, "MARKED-ANSWER"));
            var failed = await world.RunAsync(Ada, "order.price", new { orderId = FirstOrder });
            Assert.Equal(outcome, failed.Outcome);
            Assert.DoesNotContain("MARKED-ANSWER", failed.Text, StringComparison.Ordinal);
            // Twice more, because a GET can be repeated.
            Assert.Equal(before + 3, world.Erp.Requests.Count);
        }
    }
}
