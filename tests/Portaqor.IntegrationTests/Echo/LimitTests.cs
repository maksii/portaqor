using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Echo;
using Portaqor.Pipeline;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>How many streams there can be, and what a full instance answers.</summary>
public sealed class LimitTests(PostgresFixture postgres)
{
    private readonly Guid _contact = Guid.CreateVersion7();

    [Fact]
    public async Task The_eleventh_stream_of_a_contact_is_refused_and_a_closed_one_frees_its_place()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        var streams = new List<PageStream>();
        for (var count = 0; count < 10; count++) streams.Add(await OpenAsync(world, _contact));
        Assert.All(streams, stream => Assert.Equal(HttpStatusCode.OK, stream.Status));

        await using (var refused = await OpenAsync(world, _contact))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.Status);
            await refused.UntilAsync(() => refused.HasEnded, "end");
            Assert.Equal("limited", JsonElement.Parse(refused.Raw).GetProperty("code").GetString());
            Assert.Equal("5", Assert.Single(refused.Headers.GetValues("Retry-After")));
        }

        // Asking once needs no place, so a page with too many tabs still gets its events.
        Assert.Equal(200, (await world.AskAsync(_contact)).Status);
        await using var elsewhere = await OpenAsync(world, _contact, "partners");
        await using var other = await OpenAsync(world, Guid.CreateVersion7());
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (elsewhere.Status, other.Status));

        await streams[3].DisposeAsync();
        streams.RemoveAt(3);
        await Eventually.TrueAsync(async () =>
        {
            await using var again = await OpenAsync(world, _contact);
            return again.Status == HttpStatusCode.OK;
        }, TimeSpan.FromSeconds(2));
        foreach (var stream in streams) await stream.DisposeAsync();
        await Eventually.TrueAsync(() => world.First.Services.GetRequiredService<LiveStreams>().Count == 2);
    }

    [Fact]
    public async Task Simultaneous_devices_share_the_limit_on_each_instance_and_reconnect_during_a_burst()
    {
        await using var world = await EchoWorld.StartAsync(postgres, new() { ["Portaqor:Live:StreamsPerContact"] = "3" }, oneSite: true);
        Product[] hosts = [world.First, await world.AddInstanceAsync()];
        var token = TestContext.Current.CancellationToken;
        var sender = Guid.NewGuid();
        world.Rules.Roles[_contact] = ["Manager", "Reviewer"];
        var audience = new LiveAudience(["Manager", "Reviewer"], [_contact]);
        var live = world.System().Live;
        object[] form = [new { name = "form", key = "a" }];
        await using var outside = await world.OpenAsync(sender);
        await outside.UntilAsync("ready");
        var active = new List<PageStream>();
        try
        {
            var groups = await Task.WhenAll(hosts.Select(host => Task.WhenAll(Enumerable.Range(0, 5)
                .Select(_ => world.OpenAsync(_contact, form, on: host)))));
            active.AddRange(groups.SelectMany(group => group));
            foreach (var group in groups)
            {
                Assert.Equal(3, group.Count(stream => stream.Status == HttpStatusCode.OK));
                Assert.Equal(2, group.Count(stream => stream.Status == HttpStatusCode.TooManyRequests));
            }

            var accepted = groups.Select(group => group.Where(stream => stream.Status == HttpStatusCode.OK).ToArray()).ToArray();
            await Task.WhenAll(accepted.SelectMany(group => group).Select(stream => stream.UntilAsync("ready")));
            await live.SendAsync(audience, new Greeting("first"), token);
            await Task.WhenAll(accepted.SelectMany(group => group).Select(stream => stream.UntilAsync("message")));
            // Even while full, a separate device can poll and the same contact counts only once.
            Assert.Equal(200, (await world.AskAsync(_contact, form, polling: true)).Status);
            Assert.Equal(1, await live.Presence.CountAsync("form", "a", token));
            var moving = accepted.SelectMany(group => group.Skip(1)).ToArray();
            var after = moving.Select(stream => stream.Position).ToArray();
            Assert.All(after, Assert.NotNull);
            foreach (var stream in moving) active.Remove(stream);
            await Task.WhenAll(moving.Select(stream => stream.DisposeAsync().AsTask()));
            await Eventually.TrueAsync(() => hosts[0].Services.GetRequiredService<LiveStreams>().Count == 2
                && hosts[1].Services.GetRequiredService<LiveStreams>().Count == 1);

            await live.SendAsync(audience, new Greeting("offline"), token);
            var reconnecting = Task.WhenAll(after.Select((position, index) =>
                world.OpenAsync(_contact, form, after: position, on: hosts[index < 2 ? 1 : 0])));
            var messages = Enumerable.Range(0, 24).Select(number => $"item-{number}").ToArray();
            var publishing = Task.WhenAll(messages.Select((message, index) =>
                world.Call(sender, hosts[index % hosts.Length]).Live.SendAsync(audience, new Greeting(message), token)));
            var back = await reconnecting;
            active.AddRange(back);
            await publishing;
            await live.BroadcastAsync(new Maintenance(3), token);
            await outside.ShowsAsync("""message {"type":"maintenance","data":{"minutes": 3}}""");
            var expected = messages.Append("offline").Order(StringComparer.Ordinal).ToArray();
            string?[]? order = null;
            foreach (var page in accepted.Select(group => group[0]).Concat(back))
            {
                await page.UntilAsync(() => page.Events.Any(item => item.Event == "message" && item.Text("type") == "maintenance"), "the final notice");
                var delivered = page.Events.Where(item => item.Event == "message" && item.Text("type") == "greeting")
                    .Select(item => JsonElement.Parse(item.Data).GetProperty("data").GetProperty("text").GetString()).ToArray();
                if (back.Contains(page)) Assert.DoesNotContain("first", delivered);
                else Assert.Single(delivered, text => text == "first");
                var burst = delivered.Where(text => text != "first").ToArray();
                Assert.Equal(expected, burst.Order(StringComparer.Ordinal));
                order ??= burst;
                Assert.Equal(order, burst);
            }

            Assert.Equal(1, await live.Presence.CountAsync("form", "a", token));
        }
        finally
        {
            foreach (var stream in active) await stream.DisposeAsync();
        }
    }

    [Fact]
    public async Task All_streams_of_a_contact_together_follow_a_limited_number_of_topics()
    {
        await using var world = await EchoWorld.StartAsync(postgres, new() { ["Portaqor:Live:TopicsPerContact"] = "60" }, oneSite: true);
        object[] Topics(int from, int count) => [.. Enumerable.Range(from, count).Select(number => new { name = "topic", key = $"{number}" })];

        await using var first = await world.OpenAsync(_contact, Topics(0, 50));
        await using var same = await world.OpenAsync(_contact, Topics(0, 50));
        await using var tooMany = await world.OpenAsync(_contact, Topics(45, 16));
        await using var fits = await world.OpenAsync(_contact, Topics(45, 15));

        Assert.Equal([200, 200, 429, 200], new[] { first, same, tooMany, fits }.Select(stream => (int)stream.Status));
        // It is refused before anybody is asked about its topics.
        Assert.Equal(3, world.Rules.Questions.Count);
    }

    [Fact]
    public async Task A_full_instance_keeps_places_for_other_sites_and_for_people_who_signed_in()
    {
        await using var world = await EchoWorld.StartAsync(postgres, new() { ["Portaqor:Live:StreamsPerInstance"] = "20", ["Portaqor:Live:StreamsPerVisitorAddress"] = "10" });
        var streams = new List<PageStream>();
        async Task<int> CountAsync(Func<Task<PageStream>> open, int most)
        {
            for (var count = 0; count <= most; count++)
            {
                streams.Add(await open());
                if (streams[^1].Status == HttpStatusCode.OK) continue;
                Assert.Equal(HttpStatusCode.ServiceUnavailable, streams[^1].Status);
                return count;
            }

            return most + 1;
        }

        // 20 percent for visitors, 75 percent for one site, and the rest for the other sites.
        Assert.Equal(4, await CountAsync(() => VisitAsync(world), 20));
        Assert.Equal(11, await CountAsync(() => OpenAsync(world, Guid.CreateVersion7()), 20));
        Assert.Equal(5, await CountAsync(() => OpenAsync(world, Guid.CreateVersion7(), "partners"), 20));
        Assert.Equal(0, await CountAsync(() => OpenAsync(world, Guid.CreateVersion7(), "shop"), 20));

        // A visitor on customers frees a place for its address, visitors, the site and the whole instance at once.
        await streams[0].DisposeAsync();
        streams.RemoveAt(0);
        await Eventually.TrueAsync(() => world.First.Services.GetRequiredService<LiveStreams>().Count == 19);
        Assert.Equal(1, await CountAsync(() => VisitAsync(world), 1));

        foreach (var stream in streams) await stream.DisposeAsync();
        await Eventually.TrueAsync(() => world.First.Services.GetRequiredService<LiveStreams>().Count == 0);
    }

    [Fact]
    public async Task One_address_has_at_most_three_streams_of_visitors()
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true);
        var streams = new List<PageStream>();
        for (var count = 0; count < 4; count++) streams.Add(await VisitAsync(world));

        Assert.Equal([200, 200, 200, 429], streams.Select(stream => (int)stream.Status));
        await streams[0].DisposeAsync();
        streams.RemoveAt(0);
        await Eventually.TrueAsync(() => world.First.Services.GetRequiredService<LiveStreams>().Count == 2);
        await using var again = await VisitAsync(world);
        Assert.Equal(HttpStatusCode.OK, again.Status);
        await using var contact = await OpenAsync(world, _contact);
        Assert.Equal(HttpStatusCode.OK, contact.Status);
        foreach (var stream in streams) await stream.DisposeAsync();
    }

    private static Task<PageStream> OpenAsync(EchoWorld world, Guid contact, string site = "customers") => world.OpenAsync(contact, site: site);

    private static async Task<PageStream> VisitAsync(EchoWorld world)
    {
        var (job, key) = (Guid.CreateVersion7(), System.Buffers.Text.Base64Url.EncodeToString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        world.Rules.AddJob(job, "customers", RequestKeys.HashOfVisitor(key));
        return await PageStream.OpenAsync(world.Client(null), "customers", new { jobs = new[] { job } }, key);
    }
}
