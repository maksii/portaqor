using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.EndToEnd.DeskWorld;

namespace Portaqor.IntegrationTests.EndToEnd;

/// <summary>What every way into the product refuses, and what nobody can send at all.</summary>
public sealed class EntryTests(PostgresFixture postgres)
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A call of a contact, one of a visitor, the start of a job and a call of another system get the same answers to the same faults.</summary>
    [Fact]
    public async Task One_set_of_refusals_holds_for_all_four_entries()
    {
        await using var world = await StartAsync(postgres, new DeskOptions { Settings = { ["Portaqor:Limits:FailedPublicCall"] = "00:00:00.010" } });
        var import = $$"""{"accountId":"{{North}}","dryRun":true}""";
        Entry[] entries =
        [
            new("call", """{"title":"x","description":"x"}""", """{"title":1,"description":"x"}""", Page(Ada, "operations/case.create")),
            new("visitor", """{"caseNumber":"C-1001","postcode":"90101","captcha":"person"}""", """{"caseNumber":1,"postcode":"90101"}""", Page(null, "operations/case.status")),
            new("job", import, import.Replace("true", "1", StringComparison.Ordinal), Page(Ada, "jobs/orders.import", ("orders.csv", "SO-1;1"u8.ToArray()))),
            new("system", """{"number":"SO-1001","on":"2026-12-01T08:00:00Z"}""", """{"number":1,"on":"2026-12-01T08:00:00Z"}""", HookAsync),
        ];
        var faults = new Dictionary<string, (string Outcome, Func<Entry, string> Body)>
        {
            ["a field twice"] = ("400 invalid", entry => entry.Good.Insert(1, entry.Good[1..entry.Good.IndexOf(',', StringComparison.Ordinal)] + ",")),
            ["a field missing"] = ("400 invalid", entry => "{" + entry.Good[(entry.Good.IndexOf(',', StringComparison.Ordinal) + 1)..]),
            ["another type"] = ("400 invalid", entry => entry.Wrong),
            ["null"] = ("400 invalid", _ => "null"),
            ["no JSON"] = ("400 invalid", _ => "<case/>"),
            ["two values"] = ("400 invalid", entry => entry.Good + entry.Good),
            ["too large"] = ("413 too_large", entry => entry.Good.Insert(1, new string(' ', 1_100_000))),
        };

        foreach (var (fault, (outcome, body)) in faults)
        {
            var answers = new List<string>();
            foreach (var entry in entries) answers.Add($"{entry.Name}: {(await entry.SendAsync(world, body(entry), true)).Outcome}");
            Assert.True(answers.All(answer => answer.EndsWith($": {outcome}", StringComparison.Ordinal)), $"{fault}: {string.Join(", ", answers)}");
        }

        // Another system may send more than the consumer reads. A page may not.
        foreach (var entry in entries) Assert.Equal(entry.Name == "system" ? "202 " : "400 invalid", (await entry.SendAsync(world, entry.Good.Insert(1, "\"extra\":1,"), true)).Outcome);

        // Whoever does not prove who he is, or that he is a person, comes no further.
        var strangers = new List<string>();
        foreach (var entry in entries) strangers.Add((await entry.SendAsync(world, entry.Good.Replace("person", "robot", StringComparison.Ordinal), false)).Outcome);
        Assert.Equal(["401 sign_in", "403 denied", "401 sign_in", "401 sign_in"], strangers);
        // Only the message with the additional field has started something.
        Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE job_type NOT LIKE 'catchup:%'"));
        Assert.DoesNotContain(world.Dataverse.Rows("smp_case"), row => (string?)row["smp_title"] == "x");

        // The same bodies without a fault.
        foreach (var entry in entries) Assert.InRange((await entry.SendAsync(world, entry.Good, true)).Status, 200, 202);
    }

    /// <summary>The token is genuine each time. Only its contact is not one of this environment, or not one at all.</summary>
    [Fact]
    public async Task A_token_needs_an_active_contact_of_the_environment()
    {
        await using var world = await StartAsync(postgres, new DeskOptions { HasMorePortals = true });
        Guid inactive = Contact(90), foreign = Contact(91);
        world.Dataverse.Add("contact", inactive, new { fullname = "Was Here", statecode = 1 });
        world.Other.Add("contact", foreign, new { fullname = "Of The Shop" });

        foreach (var (contact, outcome) in new[]
        {
            ("nobody", "401 sign_in"), ($"{Guid.Empty}", "401 sign_in"), ($"{{{Ada}}}", "401 sign_in"), ("", "401 sign_in"),
            ($"{Contact(92)}", "403 denied"), ($"{inactive}", "403 denied"), ($"{foreign}", "403 denied"), ($"{Ada}", "200"),
        })
        {
            var token = world.Site().Portal.Create(new PortalContact(Ada)).With(it => it.Claims["sub"] = contact).Sign();
            var answer = await new PageCall(world.First.Url, "customers", world.Site().Portal.Url, token, "operations/case.list", new { }).SendAsync();
            Assert.True(answer.Outcome == outcome, $"'{contact}': {answer.Outcome}");
        }

        Assert.Equal("200", (await world.RunAsync(foreign, "case.list", new { }, site: "shop")).Outcome);
    }

    /// <summary>Names, page tokens, sizes and keys that a page sends are values and never a part of a query or an address.</summary>
    [Fact]
    public async Task A_page_cannot_send_a_part_of_a_query()
    {
        await using var world = await StartAsync(postgres);
        Assert.Equal(200, (await world.RunAsync(Ada, "case.list", new { })).Status);
        var sent = world.Dataverse.Requests.All.Count;
        string[] hostile =
        [
            "<fetch><entity name='smp_case'><all-attributes/></entity></fetch>", "smp_cases?$filter=true", "smp_internalnote", "' or 1 eq 1", "../contacts", "*", "'; DROP TABLE portaqor.job; --", "%00", "\u202e",
        ];

        foreach (var text in hostile)
        {
            Assert.Equal("400 invalid", (await world.RunAsync(Ada, "case.list", new { page = text })).Outcome);
            Assert.Equal("400 invalid", (await world.RunAsync(Ada, "case.read", new { id = text })).Outcome);
            Assert.Equal("400 invalid", (await world.RunAsync(Ada, "case.files.list", new { recordId = OfAda, page = text })).Outcome);
            foreach (var path in new[] { $"operations/{Uri.EscapeDataString(text)}", $"jobs/{Uri.EscapeDataString(text)}" })
            {
                var answer = await new PageCall(world.First.Url, "customers", world.Site().Portal.Url, world.Site().Portal.Token(Ada), path, new { }).SendAsync();
                Assert.True(answer.Status is >= 400 and < 500, $"{path}: {answer.Outcome}");
            }

            await using var stream = await world.OpenAsync(Ada, cases: [OfAda]);
            var topics = await new PageCall(world.First.Url, "customers", world.Site().Portal.Url, world.Site().Portal.Token(Ada), "events", new { scopes = new[] { new { name = text, key = text } }, jobs = Array.Empty<string>() })
            {
                Change = request => request.Headers.Add("Accept", "application/json"),
            }.SendAsync();
            Assert.True(topics.Status is >= 400 and < 500 || topics.Text.Contains("\"refused\":[0]", StringComparison.Ordinal), topics.Text);
        }

        // The case of the open streams is the only thing that Dataverse was asked about since then.
        var asked = world.Dataverse.Requests.All.Skip(sent).Select(request => request.DecodedAddress).ToList();
        Assert.DoesNotContain(asked, address => hostile.Any(text => text.Length > 2 && address.Contains(text, StringComparison.Ordinal)));
        // A search text is a value of a condition, also when it looks like something else.
        Assert.Empty((await world.RunAsync(Ada, "case.list", new { search = "x\" /></filter><all-attributes /><filter>" })).Json.GetProperty("items").EnumerateArray());
        Assert.Empty((await world.RunAsync(Ada, "case.list", new { search = "%" })).Json.GetProperty("items").EnumerateArray());
    }

    private static Func<DeskWorld, string, bool, Task<PageAnswer>> Page(Guid? contact, string path, (string, byte[])? file = null) => (world, body, isKnown) =>
    {
        var portal = world.Site().Portal;
        return new PageCall(world.First.Url, "customers", portal.Url, isKnown && contact is { } id ? portal.Token(id) : null, path, body) { File = file }.SendAsync();
    };

    private static async Task<PageAnswer> HookAsync(DeskWorld world, string body, bool isKnown)
    {
        var (id, time) = ($"{Guid.NewGuid():N}", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(world.First.Url, "/v1/hooks/erp/order.shipped")) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("webhook-id", id);
        request.Headers.Add("webhook-timestamp", time);
        request.Headers.Add("webhook-signature", Sign(id, time, isKnown ? body : "something else"));
        return await PageAnswer.ReadAsync(await Http.SendAsync(request, Token));
    }

    /// <param name="Name">For the message of a failed test.</param>
    /// <param name="Good">An input that is accepted.</param>
    /// <param name="Wrong">The same with a value of another type.</param>
    /// <param name="SendAsync">Sends a body, with or without what proves who sends it.</param>
    private sealed record Entry(string Name, string Good, string Wrong, Func<DeskWorld, string, bool, Task<PageAnswer>> SendAsync);
}
