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
