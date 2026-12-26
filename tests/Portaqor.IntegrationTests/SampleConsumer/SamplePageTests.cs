using System.Net;
using System.Text.Json;
using Portaqor.IntegrationTests.Admin;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.SampleConsumer;

/// <summary>What the pages of <c>samples/environment</c> ask the sample host, on every portal and organization.</summary>
[Collection(MirageGroup.Name)]
public sealed class SamplePageTests(PostgresFixture postgres, MirageFixture mirage)
{
    [Fact]
    public async Task The_case_pages_work_for_contacts_of_every_portal_and_for_visitors()
    {
        await using var host = await SampleHost.StartAsync(postgres, await mirage.EnvironmentAsync());

        // List, search, read, create, change and the version that protects a change of somebody else.
        var list = await host.RunAsync("ada", "customers", "case.list", new { });
        Assert.True(list.Status == HttpStatusCode.OK, list.Text);
        Assert.Equal(["C-1001", "C-1002", "C-1007"], Numbers(list.Json));
        Assert.Equal(["C-1002"], Numbers((await host.RunAsync("ada", "customers", "case.list", new { search = "valve" })).Json));
        var created = await host.RunAsync("ada", "customers", "case.create", new { title = "Noisy fan", description = "Since Monday" });
        Assert.True(created.Status == HttpStatusCode.OK, created.Text);
        var id = created.Json.GetProperty("id").GetGuid();
        var read = (await host.RunAsync("ada", "customers", "case.read", new { id })).Json;
        Assert.Equal(("Noisy fan", "Since Monday"), (read.GetProperty("smp_title").GetString(), read.GetProperty("smp_description").GetString()));
        var change = new { caseId = id, title = "Noisy fan", description = "Worse now", version = read.GetProperty("@version").GetString() };
        Assert.Equal("200", (await host.RunAsync("ada", "customers", "case.update", change)).Outcome);
        Assert.Equal("409 conflict", (await host.RunAsync("ada", "customers", "case.update", change)).Outcome);

        // Comments like a chat, and who is typing.
        Assert.Equal("200", (await host.RunAsync("ada", "customers", "case.comment", new { caseId = id, text = "Is anybody there?" })).Outcome);
        var comment = Assert.Single((await host.RunAsync("ada", "customers", "case.comments", new { caseId = id })).Json.GetProperty("items").EnumerateArray());
        Assert.Equal(("Is anybody there?", true), (comment.GetProperty("smp_text").GetString(), comment.GetProperty("mine").GetBoolean()));
        Assert.Equal("200", (await host.RunAsync("ada", "customers", "case.typing", new { caseId = id, isTyping = true })).Outcome);
        // The entry is saved when the call has succeeded, so the next one sees it.
        var typing = (await host.RunAsync("ada", "customers", "case.typing", new { caseId = id })).Json.GetProperty("items");
        Assert.Equal(1, typing.GetArrayLength());

        // Another contact gets nothing of it.
        Assert.Equal("403 denied", (await host.RunAsync("cleo", "customers", "case.read", new { id })).Outcome);
        Assert.Equal(["C-1004", "C-1008"], Numbers((await host.RunAsync("cleo", "customers", "case.list", new { })).Json));

        // The other portals: enhanced data model, enhanced authorization, and the other organization.
        Assert.Equal(["C-1001", "C-1002", "C-1007"], Numbers((await host.RunAsync("dario", "partners", "case.list", new { })).Json));
        Assert.Contains("C-1009", Numbers((await host.RunAsync("jonas", "suppliers", "case.list", new { })).Json));
        Assert.Equal(["C-1101", "C-1102"], Numbers((await host.RunAsync("ada2", "field", "case.list", new { })).Json));

        // A visitor who knows the number and the postcode, with the check of a person.
        var question = new { caseNumber = "C-1001", postcode = "90101", captcha = "person" };
        var status = (await host.RunAsync(null, "customers", "case.status", question)).Json;
        Assert.Equal("Pump does not start", status.GetProperty("smp_title").GetString());
        Assert.Equal("403 denied", (await host.RunAsync(null, "customers", "case.status", new { question.caseNumber, postcode = "1", question.captcha })).Outcome);
        Assert.Equal("403 denied", (await host.RunAsync(null, "customers", "case.status", new { question.caseNumber, question.postcode, captcha = "robot" })).Outcome);
        var key = SampleHost.Key(null);
        var report = await host.StartJobAsync(null, "customers", "case.report", question, key: key);
        Assert.True(report.Status == HttpStatusCode.Accepted, report.Text);
        var done = await host.WaitForJobAsync(null, "customers", report.Json.GetProperty("id").GetString()!, ["succeeded"], key);
        Assert.Equal("Pump does not start", done.GetProperty("result").GetProperty("smp_title").GetString());
    }

    [Fact]
    public async Task A_long_conversation_shows_its_newest_comments()
    {
        var settings = new Dictionary<string, string?> { ["Portaqor:Limits:PerMinute"] = "200" };
        await using var host = await SampleHost.StartAsync(postgres, await mirage.EnvironmentAsync(), settings);
        var id = (await host.RunAsync("ada", "customers", "case.create", new { title = "Long talk", description = "" })).Json.GetProperty("id").GetGuid();

        async Task CommentAsync(string text) =>
            Assert.Equal("200", (await host.RunAsync("ada", "customers", "case.comment", new { caseId = id, text })).Outcome);

        // As many as the list shows, and then one more.
        for (var number = 1; number <= 100; number++) await CommentAsync($"Comment {number}");
        // Dataverse keeps the time of a record to the second, and only a later second makes a comment the newest one.
        await Task.Delay(1100, TestContext.Current.CancellationToken);
        await CommentAsync("The newest comment");

        var items = (await host.RunAsync("ada", "customers", "case.comments", new { caseId = id })).Json.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(100, items.Length);
        Assert.Equal("The newest comment", items[^1].GetProperty("smp_text").GetString());
    }

    [Fact]
    public async Task A_case_has_files()
    {
        await using var host = await SampleHost.StartAsync(postgres, await mirage.EnvironmentAsync());
        var id = (await host.RunAsync("ada", "customers", "case.create", new { title = "Files", description = "" })).Json.GetProperty("id").GetGuid();

        using var client = await host.Sites.ClientAsync(host.Url, "ada", "customers");
        client.DefaultRequestHeaders.Add("Idempotency-Key", SampleHost.Key("ada"));
        using var form = new MultipartFormDataContent
        {
            { new StringContent($$"""{"recordId":"{{id}}"}""", System.Text.Encoding.UTF8, "application/json"), "input" },
            { new ByteArrayContent("the pump is broken"u8.ToArray()), "file", "pump.txt" },
        };
        using var uploaded = await client.PostAsync(new Uri("/v1/customers/operations/case.files.upload", UriKind.Relative), form, TestContext.Current.CancellationToken);
        Assert.True(uploaded.StatusCode == HttpStatusCode.OK, await uploaded.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var files = (await host.RunAsync("ada", "customers", "case.files.list", new { recordId = id })).Json.GetProperty("items");
        var file = Assert.Single(files.EnumerateArray());
        var download = await host.RunAsync("ada", "customers", "case.files.download", new { recordId = id, fileId = file.GetProperty("id").GetGuid() });
        Assert.Equal("the pump is broken", download.Text);
        Assert.Equal("403 denied", (await host.RunAsync("cleo", "customers", "case.files.list", new { recordId = id })).Outcome);
        Assert.Equal("200", (await host.RunAsync("ada", "customers", "case.files.delete", new { recordId = id, fileId = file.GetProperty("id").GetGuid() })).Outcome);
    }

    [Fact]
    public async Task An_access_path_over_the_access_table_gives_the_cases_of_the_accounts()
    {
        await using var host = await SampleHost.StartAsync(postgres, await mirage.EnvironmentAsync());

        // Fernhollow Group with all accounts below it, including the inactive one and its child.
        var group = new[] { "C-1001", "C-1002", "C-1003", "C-1004", "C-1007", "C-1009", "C-1010", "C-1011" };
        Assert.Equal(group, await DeskAsync("petra"));
        Assert.Equal(group, await DeskAsync("vera"));
        // Branch manager of North with the depot below it, and viewer of Ostrel.
        Assert.Equal(["C-1001", "C-1002", "C-1003", "C-1005", "C-1006", "C-1007"], await DeskAsync("elin"));
        Assert.Equal(["C-1004", "C-1009", "C-1010"], await DeskAsync("cora"));
        Assert.Equal(["C-1003"], await DeskAsync("oona"));
        // Expired, in the future, inactive or without a role.
        Assert.Empty(await DeskAsync("ines"));
        // Dario has a row, but not the role of the partner desk.
        Assert.Equal("403 denied", (await host.RunAsync("dario", "partners", "desk.cases", new { })).Outcome);
        // The portal gives these contacts no case without the path.
        Assert.Empty(Numbers((await host.RunAsync("petra", "partners", "case.list", new { })).Json));

        // Only an administrator or a branch manager changes: a viewer reads.
        var caseId = (await host.RunAsync("petra", "partners", "desk.cases", new { search = "Pump" })).Json.GetProperty("items")[0].GetProperty("smp_caseid").GetGuid();
        var read = await host.RunAsync("vera", "partners", "desk.case", new { id = caseId });
        Assert.True(read.Status == HttpStatusCode.OK, read.Text);
        var version = read.Json.GetProperty("@version").GetString();
        var change = new { caseId, title = "Pump does not start", description = "Seen by the partner desk", version };
        Assert.Equal("403 denied", (await host.RunAsync("vera", "partners", "desk.update", change)).Outcome);
        Assert.Equal("403 denied", (await host.RunAsync("cora", "partners", "desk.case", new { id = caseId })).Outcome);
        var updated = await host.RunAsync("elin", "partners", "desk.update", change);
        Assert.True(updated.Status == HttpStatusCode.OK, updated.Text);
        // The path is for this portal only.
        Assert.Equal("403 denied", (await host.RunAsync("ada", "customers", "desk.cases", new { })).Outcome);

        async Task<string[]> DeskAsync(string contact)
        {
            var answer = await host.RunAsync(contact, "partners", "desk.cases", new { });
            Assert.True(answer.Status == HttpStatusCode.OK, $"{contact}: {answer.Text}");
            return Numbers(answer.Json);
        }
    }

    private static string[] Numbers(JsonElement list) =>
        [.. list.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("smp_number").GetString()!).Order(StringComparer.Ordinal)];
}
