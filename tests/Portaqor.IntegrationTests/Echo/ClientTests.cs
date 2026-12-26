using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>The browser client of <c>src/client</c>, run by Node, against real instances.</summary>
public sealed class ClientTests(PostgresFixture postgres)
{
    private readonly Guid _contact = Guid.CreateVersion7();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_page_follows_over_planned_ends_and_lost_instances_without_a_gap()
    {
        // A stream ends after a second, so the page opens several during the test.
        await using var world = await EchoWorld.StartAsync(postgres, new() { ["Portaqor:Live:StreamDuration"] = "00:00:01" }, oneSite: true);
        var second = await world.AddInstanceAsync();
        await using var proxy = await SwitchProxy.StartAsync(second.Url);
        await using var page = Start(world, _contact, proxy.Url);
        await page.UntilAsync("[\"ready\"]");

        for (var number = 1; number <= 60; number++)
        {
            await world.System().Live.SendAsync("topic", "a", new Comment("n", number), Token);
            // Half a second before the planned end, in the middle of the events.
            if (number < 45 && number % 15 == 7)
            {
                proxy.Target = proxy.Target == second.Url ? world.First.Url : second.Url;
                proxy.Break();
            }

            if (number == 45)
            {
                proxy.Target = world.First.Url;
                await second.StopAsync();
            }

            await Task.Delay(60, Token);
        }

        await page.UntilAsync(Message(60));
        Assert.Equal(Enumerable.Range(1, 60).Select(Message), page.Lines.Where(line => line.StartsWith("[\"message", StringComparison.Ordinal)).Distinct());
        Assert.True(proxy.Requests.Streams >= 3, $"{proxy.Requests}");
        Assert.Equal(0, proxy.Requests.Questions);
        // The page reads its state once. After that the events are enough.
        Assert.Equal(["[\"mode\",\"live\"]", "[\"ready\"]"], page.Lines.Where(line => line is "[\"ready\"]" or "[\"reset\"]" or "[\"mode\",\"live\"]").Take(2));
        Assert.DoesNotContain("[\"reset\"]", page.Lines);
        Assert.Single(page.Lines, "[\"ready\"]");
    }

    [Fact]
    public async Task The_page_reads_its_state_again_after_a_reset()
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true);
        await using var page = Start(world, _contact, world.First.Url);
        await page.UntilAsync("[\"ready\"]");
        await world.ChangeAsync("a");
        await page.UntilAsync("[\"changed\",\"a\"]");

        await world.ExecuteAsync(
            """
            INSERT INTO portaqor.event (tx, environment, site, topic, kind, subject)
            VALUES (((pg_current_xact_id()::text)::bigint + 1000000)::text::xid8, 'main', 'customers', 'main/customers/scope/topic/x', 'changed', 'topic')
            """);
        await page.UntilAsync("[\"reset\"]");
        await world.System().Live.SendAsync("topic", "a", new Comment("n", 1), Token);
        await page.UntilAsync(Message(1));
        Assert.Single(page.Lines, "[\"reset\"]");
    }

    [Fact]
    public async Task The_page_learns_which_topic_it_has_lost()
    {
        var time = new FastTime(20);
        await using var world = await EchoWorld.StartAsync(postgres, new() { ["Portaqor:Live:SlowReader"] = "00:01:00", ["Portaqor:Live:StreamDuration"] = "00:30:00" }, time, oneSite: true);
        await using var page = Start(world, _contact, world.First.Url);
        await page.UntilAsync("[\"ready\"]");

        world.Rules.Refuse(_contact, "topic/a");

        await page.UntilAsync("[\"refused\",[{\"name\":\"topic\",\"key\":\"a\"}]]");
        await world.ChangeAsync("a");
        await world.ChangeAsync("b");
        await page.UntilAsync("[\"changed\",\"b\"]");
        Assert.DoesNotContain("[\"changed\",\"a\"]", page.Lines);
    }

    [Fact]
    public async Task Behind_a_proxy_that_holds_answers_back_the_page_asks_and_misses_nothing()
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true);
        await using var proxy = await SwitchProxy.StartAsync(world.First.Url);
        proxy.IsHolding = true;
        await using var page = Start(world, _contact, proxy.Url);
        await page.UntilAsync("[\"mode\",\"polling\"]");
        await page.UntilAsync("[\"ready\"]");

        for (var number = 1; number <= 40; number++)
        {
            await world.System().Live.SendAsync("topic", "a", new Comment("n", number), Token);
            await Task.Delay(20, Token);
        }

        await page.UntilAsync(Message(40));
        Assert.Equal(Enumerable.Range(1, 40).Select(Message), page.Lines.Where(line => line.StartsWith("[\"message", StringComparison.Ordinal)));
        Assert.Equal(1, proxy.Requests.Streams);
        Assert.True(proxy.Requests.Questions > 3, $"{proxy.Requests}");
        Assert.DoesNotContain("[\"reset\"]", page.Lines);
    }

    [Fact]
    public async Task A_page_with_too_many_streams_asks_instead()
    {
        await using var world = await EchoWorld.StartAsync(postgres, new() { ["Portaqor:Live:StreamsPerContact"] = "1" }, oneSite: true);
        await using var first = await world.OpenAsync(_contact);
        await first.UntilAsync("ready");
        await using var page = Start(world, _contact, world.First.Url);
        await page.UntilAsync("[\"mode\",\"polling\"]", TimeSpan.FromSeconds(20));

        await world.ChangeAsync("a");
        await page.UntilAsync("[\"changed\",\"a\"]");
    }

    private static LivePage Start(EchoWorld world, Guid contact, Uri api) =>
        LivePage.Start(world.First, contact, api, [new { name = "topic", key = "a" }, new { name = "topic", key = "b" }], []);

    private static string Message(int number) => $$"""["message","comment.added",{"text":"n","number":{{number}}}]""";
}
