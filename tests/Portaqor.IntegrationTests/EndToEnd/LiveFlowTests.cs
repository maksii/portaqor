using System.Globalization;
using System.Text.Json;
using Portaqor.IntegrationTests.Echo;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.EndToEnd.DeskWorld;

namespace Portaqor.IntegrationTests.EndToEnd;

/// <summary>Open pages on two instances: a conversation, who is typing, and changes that somebody makes in Dataverse.</summary>
public sealed class LiveFlowTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_form_save_notifies_its_viewers_once_and_counts_contacts_instead_of_tabs_or_list_rows()
    {
        await using var world = await StartAsync(postgres, new DeskOptions
        {
            Register = p => p.Add<Sample.Cases.CaseModule>(),
        });
        var second = await world.AddInstanceAsync();
        await EchoWorld.IsReadingAsync(second);
        await using var list = await world.OpenAsync(Ada, cases: [OfBram]);
        var viewers = new { caseId = OfBram };
        Assert.Equal(0, await CountAsync());
        await using var first = await FormAsync(Ada, OfBram, world.First);
        await using var anotherTab = await FormAsync(Ada, OfBram, second);
        await using var otherCase = await FormAsync(Ada, OfAda, second);
        await using var refused = await FormAsync(Cleo, OfBram, second);
        Assert.Equal("403 denied", (await world.RunAsync(Cleo, "case.viewers", viewers)).Outcome);
        await Eventually.PassesAsync(async () => Assert.Equal(1, await CountAsync()));
        await using (var editor = await FormAsync(Bram, OfBram, second))
        {
            await Eventually.PassesAsync(async () => Assert.Equal(2, await CountAsync()));
            var version = (await world.RunAsync(Bram, "case.read", new { id = OfBram })).Json.GetProperty("@version").GetString();
            var input = new { caseId = OfBram, title = "Repaired", description = "Private edit", version };
            const string Key = "form-edit-00000001";
            Assert.Equal(200, (await world.RunAsync(Bram, "case.form.save", input, key: Key, on: second)).Status);
            Assert.Equal(200, (await world.RunAsync(Bram, "case.form.save", input, key: Key)).Status);
            Assert.Equal("409 conflict", (await world.RunAsync(Bram, "case.form.save", input)).Outcome);
            await list.ShowsAsync($$"""changed {"scope":"case","key":"{{OfBram}}"}""");
            await first.UntilAsync("message");
            var data = JsonElement.Parse(first.Events.Single(e => e.Event == "message").Data).GetProperty("data");
            var eventId = data.GetProperty("eventId").GetGuid();
            Assert.NotEqual(Guid.Empty, eventId);
            foreach (var form in new[] { first, anotherTab, editor })
            {
                await form.UntilAsync("message");
                var message = JsonElement.Parse(Assert.Single(form.Events, e => e.Event == "message").Data);
                Assert.Equal("case.edited", message.GetProperty("type").GetString());
                Assert.Equal("case-form", message.GetProperty("scope").GetString());
                Assert.Equal(OfBram, message.GetProperty("key").GetGuid());
                var payload = message.GetProperty("data");
                Assert.Equal(["count", "eventId"], payload.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
                Assert.Equal(2, payload.GetProperty("count").GetInt32());
                Assert.Equal(eventId, payload.GetProperty("eventId").GetGuid());
            }
            foreach (var page in new[] { otherCase, refused }) Assert.Single(page.Events);
        }
        await Eventually.PassesAsync(async () => Assert.Equal(1, await CountAsync()));

        async Task<int> CountAsync()
        {
            var answer = await world.RunAsync(Ada, "case.viewers", viewers);
            Assert.Equal(200, answer.Status);
            return answer.Json.GetProperty("count").GetInt32();
        }

        async Task<PageStream> FormAsync(Guid user, Guid id, Product instance)
        {
            var page = await PageStream.OpenAsync(world.Client(user, on: instance), "customers", new { scopes = new[] { new { name = "case-form", key = id } } });
            await page.UntilAsync("ready");
            return page;
        }
    }

    [Fact]
    public async Task Two_contacts_on_two_instances_talk_about_a_case()
    {
        await using var world = await StartAsync(postgres);
        var second = await world.AddInstanceAsync();
        await using var ada = await world.OpenAsync(Ada, cases: [OfBram]);
        await using var bram = await world.OpenAsync(Bram, cases: [OfBram], on: second);
        await using var cleo = await world.OpenAsync(Cleo, cases: [OfBram], on: second);

        await SayAsync(Ada, "Is it still leaking?", world.First);
        await bram.UntilAsync("message");
        await SayAsync(Bram, "Yes, a little.", second);
        await ada.UntilAsync(() => ada.Events.Count(received => received.Event == "message") == 2, "both messages");

        Assert.Equal("comment", bram.Events.First(received => received.Event == "message").Text("type"));
        // The message has no text: each page reads the comments with its own permission.
        Assert.DoesNotContain("leaking", bram.Raw, StringComparison.Ordinal);
        var comments = (await world.RunAsync(Bram, "case.comments", new { caseId = OfBram }, on: second)).Json.GetProperty("items").EnumerateArray()
            .Select(comment => (comment.GetProperty("smp_text").GetString(), comment.GetProperty("mine").GetBoolean())).ToList();
        Assert.Equal([("Is it still leaking?", false), ("Yes, a little.", true)], comments);
        Assert.DoesNotContain(cleo.Events, received => received.Event is "message" or "state");

        async Task SayAsync(Guid contact, string text, Product on)
        {
            var said = await world.RunAsync(contact, "case.comment", new { caseId = OfBram, text }, on: on);
            Assert.True(said.Status == 200, said.Text);
        }
    }

    [Fact]
    public async Task Everybody_at_a_case_sees_who_is_typing()
    {
        await using var world = await StartAsync(postgres);
        var second = await world.AddInstanceAsync();
        await using var bram = await world.OpenAsync(Bram, cases: [OfBram], on: second);

        await TypeAsync(Ada, true, world.First);
        await bram.UntilAsync("state");
        Assert.Equal([Ada], await WhoAsync());

        await TypeAsync(Bram, true, second);
        Assert.Equal(new[] { Ada, Bram }.Order(), (await WhoAsync()).Order());
        await TypeAsync(Ada, false, world.First);
        await bram.UntilAsync(() => bram.Events.Count(received => received.Event == "state") >= 3, "the end of the typing");
        Assert.Equal([Bram], await WhoAsync());
        Assert.Equal("403 denied", (await world.RunAsync(Cleo, "case.typing", new { caseId = OfBram, isTyping = true })).Outcome);

        async Task TypeAsync(Guid contact, bool isTyping, Product on) => Assert.Equal(200, (await world.RunAsync(contact, "case.typing", new { caseId = OfBram, isTyping }, on: on)).Status);

        async Task<List<Guid>> WhoAsync() =>
            [.. (await world.RunAsync(Bram, "case.typing", new { caseId = OfBram }, on: second)).Json.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("contact").GetGuid())];
    }

    [Fact]
    public async Task A_change_in_Dataverse_reaches_the_pages_of_those_who_may_read_the_case()
    {
        await using var world = await StartAsync(postgres);
        world.AddWebhook("case-changed", "smp_case", "Create", "Update", "Delete");
        await using var ada = await world.OpenAsync(Ada, cases: [OfBram]);
        await using var cleo = await world.OpenAsync(Cleo, cases: [OfBram]);

        // Somebody of staff, in a model-driven application.
        world.Dataverse.Update("smp_case", OfBram, new { smp_title = "Valve replaced" });

        await ada.ShowsAsync($$"""changed {"scope":"case","key":"{{OfBram}}"}""");
        Assert.Equal("Valve replaced", (await world.RunAsync(Ada, "case.read", new { id = OfBram })).Json.GetProperty("smp_title").GetString());
        Assert.Equal("system dataverse", await world.ScalarAsync<string>("SELECT originator_kind || ' ' || originator_name FROM portaqor.job WHERE job_type NOT LIKE 'catchup:%'"));
        // A change of Portaqor itself does not come back as an event of Dataverse.
        var version = (await world.RunAsync(Ada, "case.read", new { id = OfBram })).Json.GetProperty("@version").GetString();
        Assert.Equal(200, (await world.RunAsync(Ada, "case.update", new { caseId = OfBram, title = "Valve works", description = "", version })).Status);
        await world.Dataverse.WebhooksSentAsync();
        await ada.UntilAsync(() => ada.Events.Count(received => received.Event == "changed") == 2, "the change of Ada");
        Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.incoming_event"));
        Assert.Single(cleo.Events);
    }

    /// <summary>
    /// The browser client in Node, with a load balancer before two instances. The page shows a case and reads it again when it is told to. While it loses its
    /// stream in each possible way, the case changes, and afterwards the page shows what Dataverse has.
    /// </summary>
    [Fact]
    public async Task The_page_ends_with_the_right_state_after_every_kind_of_loss()
    {
        await using var world = await StartAsync(postgres, new DeskOptions { Settings = { ["Portaqor:Live:StreamDuration"] = "00:00:03" } });
        world.AddWebhook("case-changed", "smp_case", "Update");
        var second = await world.AddInstanceAsync();
        await using var proxy = await SwitchProxy.StartAsync(second.Url);
        var portal = world.Site().Portal;
        portal.TokenLifetime = TimeSpan.FromSeconds(2);
        await using var page = LivePage.Start(new LivePageSettings(proxy.Url, "customers", portal.Url, portal.ClientId, portal.SignIn(new PortalContact(Ada)))
        {
            Scopes = [new { name = "case", key = OfAda }], Shows = ("case.read", new { id = OfAda }),
        });
        await page.UntilAsync("""["ready"]""", TimeSpan.FromSeconds(20));

        await ChangeAsync("the end of its token", () => Task.CompletedTask);
        portal.TokenLifetime = TimeSpan.FromMinutes(15);
        await ChangeAsync("the planned end", () => Task.CompletedTask);
        await ChangeAsync("a lost connection of the instances to PostgreSQL", async () =>
        {
            Assert.InRange(await world.ScalarAsync<long>("SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = current_database() AND query LIKE 'LISTEN%'"), 2, 9);
        });
        await ChangeAsync("a stopped instance", async () =>
        {
            proxy.Target = world.First.Url;
            proxy.Break();
            await second.StopAsync();
        });

        // Changes in Dataverse before, during and after the loss, until the page has opened another stream.
        async Task ChangeAsync(string loss, Func<Task> loseAsync)
        {
            var streams = proxy.Requests.Streams;
            var title = "";
            for (var number = 1; number < 5 || proxy.Requests.Streams == streams; number++)
            {
                Assert.True(number < 60, $"No new stream after {loss}.");
                title = $"Change {number} at {loss}";
                world.Dataverse.Update("smp_case", OfAda, new { smp_title = title });
                if (number == 2) await loseAsync();
                await Task.Delay(200, Token);
            }

            await page.UntilAsync(() => page.Lines.LastOrDefault(line => line.StartsWith("""["shows",""", StringComparison.Ordinal))?.Contains(title, StringComparison.Ordinal) == true, $"right state after {loss}");
        }
    }

    /// <summary>No webhook arrives for this order, as after an outage. The catch-up finds what has changed.</summary>
    [Fact]
    public async Task A_catch_up_brings_a_change_whose_webhook_got_lost()
    {
        await using var world = await StartAsync(postgres);
        using var staff = await world.SignInStaffAsync();
        await CatchUpAsync(1);
        // The first run has announced every order. A page that opens right after it can still get that.
        var announced = await world.ScalarAsync<long>("SELECT max(seq) FROM portaqor.event");
        await using var page = await world.OpenAsync(Bram, orders: [FirstOrder]);

        world.Dataverse.Update("smp_order", FirstOrder, new { smp_total = 130m });
        await CatchUpAsync(2);

        await page.UntilAsync(() => page.Events.Any(IsNew), "event of the second run");

        bool IsNew(PageEventText received) => received.ToString() == $$"""changed {"scope":"order","key":"{{FirstOrder}}"}"""
            && long.Parse(received.Id!.Split('.')[^1], CultureInfo.InvariantCulture) > announced;

        // At a full quarter of an hour the schedule itself starts one more.
        async Task CatchUpAsync(int count)
        {
            await Eventually.PassesAsync(async () => Assert.Equal(200, (int)(await staff.PostAsync("/admin/api/schedules/catchup:orders/run")).Status));
            await Eventually.PassesAsync(async () => Assert.True(await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE job_type = 'catchup:orders' AND state = 'succeeded'") >= count));
        }
    }
}
