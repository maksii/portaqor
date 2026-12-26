using System.Net;
using System.Text.Json;
using Portaqor.Pipeline;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>What a page can ask for, and what it learns about things that it may not see.</summary>
public sealed class TopicTests(EchoFixture fixture) : IClassFixture<EchoFixture>
{
    private readonly Guid _contact = Guid.CreateVersion7();
    private readonly string _key = Guid.NewGuid().ToString("N");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private EchoWorld World => fixture.World;

    [Fact]
    public async Task Forbidden_missing_and_malformed_topics_look_the_same_and_give_no_event()
    {
        var (other, own, foreign, elsewhere) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        World.Rules.AddJob(own, "customers", _contact);
        World.Rules.AddJob(foreign, "customers", other);
        World.Rules.AddJob(elsewhere, "partners", _contact);
        World.Rules.Refuse(_contact, $"topic/secret-{_key}");
        Guid[] jobs = [own, foreign, elsewhere, Guid.CreateVersion7()];
        object[] scopes =
        [
            new { name = "topic", key = _key },
            new { name = "topic", key = $"secret-{_key}" },
            new { name = "nothing", key = _key },
            new { name = "Topic", key = _key },
            new { name = "topic", key = "*" },
            new { name = "topic", key = "" },
            new { name = "topic", key = $"{_key}/../../x" },
            new { name = "topic", key = "a b" },
            new { name = "topic", key = "a%" },
            new { name = "topic", key = new string('a', 500) },
            new { name = "topic/x", key = _key },
            new { name = "contact", key = $"{other}" },
            new { name = "job", key = $"{foreign}" },
            new { name = "case", key = "not-a-guid" },
        ];
        int[] refused = [1, 2, 3, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17];
        World.Rules.Questions.Clear();

        await using var stream = await World.OpenAsync(_contact, scopes, jobs);
        await stream.UntilAsync("ready");
        var (status, once) = await World.AskAsync(_contact, scopes, jobs);

        Assert.Equal($$"""{"refused":[{{string.Join(',', refused)}}]}""", stream.Events[0].Data);
        Assert.Equal(200, status);
        Assert.Equal(refused, once.GetProperty("refused").EnumerateArray().Select(place => place.GetInt32()));
        // Nothing is asked about what cannot exist.
        Assert.All(World.Rules.Questions.Where(question => question.Contact == _contact), question => Assert.Equal([$"topic/{_key}", $"topic/secret-{_key}"], question.Scopes));

        await World.ChangeAsync($"secret-{_key}");
        await World.Call(other).Live.SendToContactAsync(other, new Greeting("not for you"), Token);
        await World.ChangeAsync(_key);
        await stream.ShowsAsync($$"""changed {"scope":"topic","key":"{{_key}}"}""");
    }

    [Fact]
    public async Task A_scope_of_another_site_is_refused_and_its_rule_is_not_asked()
    {
        await using var here = await World.OpenAsync(_contact, [new { name = "local", key = _key }]);
        await using var there = await World.OpenAsync(_contact, [new { name = "local", key = _key }], site: "partners");
        await here.UntilAsync("ready");
        await there.UntilAsync("ready");

        Assert.Equal("""{"refused":[]}""", here.Events[0].Data);
        Assert.Equal("""{"refused":[0]}""", there.Events[0].Data);
        Assert.DoesNotContain(World.Rules.Questions, question => question.Contact == _contact && question.Site == "partners");
    }

    [Fact]
    public async Task A_shared_scope_is_checked_with_the_permissions_of_the_site_of_the_reader()
    {
        object[] scopes = [new { name = "shared", key = _key }];
        World.Rules.Refuse(null, $"customers:shared/{_key}");
        await using var partners = await World.OpenAsync(_contact, scopes, site: "partners");
        await using var customers = await World.OpenAsync(_contact, scopes);
        await partners.UntilAsync("ready");
        await customers.UntilAsync("ready");

        await World.Call(_contact, site: "partners").Live.ChangedAsync("shared", _key, Token);
        await partners.ShowsAsync($$"""changed {"scope":"shared","key":"{{_key}}"}""");
        Assert.Equal(["ready {\"refused\":[0]}"], customers.Events.Select(received => received.ToString()));
        // The contact cannot send into the scope there either.
        var refusal = await Assert.ThrowsAsync<PortaqorException>(() => World.Call(_contact).Live.SendAsync("shared", _key, new Presence("x"), Token));
        Assert.Equal(ErrorCode.Denied, refusal.Code);
    }

    [Fact]
    public async Task A_contact_who_is_not_active_gets_no_stream()
    {
        World.Rules.Refuse(_contact);

        await using var stream = await World.OpenAsync(_contact, [new { name = "topic", key = _key }]);

        Assert.Equal(HttpStatusCode.Forbidden, stream.Status);
        Assert.Equal(403, (await World.AskAsync(_contact)).Status);
    }

    [Fact]
    public async Task A_visitor_follows_the_own_job_with_its_key_and_nothing_else()
    {
        var (job, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var (key, otherKey) = (NewKey(), NewKey());
        World.Rules.AddJob(job, "customers", RequestKeys.HashOfVisitor(key));
        World.Rules.AddJob(other, "customers", RequestKeys.HashOfVisitor(otherKey));
        using var client = World.Client(null);
        await using var stream = await PageStream.OpenAsync(client, "customers", new { jobs = new[] { job } }, key);
        await stream.UntilAsync("ready");
        Assert.Equal("""{"refused":[]}""", stream.Events[0].Data);
        var position = (await World.AskAsync(null, jobs: [job], jobKey: key)).Body.GetProperty("position").GetString();

        foreach (var id in new[] { other, job })
        {
            await World.ExecuteAsync(
                $$"""
                INSERT INTO portaqor.event (environment, site, topic, kind, subject, revision, payload)
                VALUES ('main', 'customers', 'main/customers/job/{{id}}', 'job', '{{id}}', 3, '{"state": "completed", "percent": 100}')
                """);
        }

        var expected = $$"""{"id":"{{job}}","state":"completed","version":3,"percent":100}""";
        await stream.ShowsAsync($"job {expected}");
        await Eventually.PassesAsync(async () =>
        {
            var (_, body) = await World.AskAsync(null, jobs: [job], after: position, jobKey: key);
            Assert.Equal(expected, Assert.Single(body.GetProperty("events").EnumerateArray()).GetProperty("data").GetRawText());
        });

        // A job of somebody else looks like one that does not exist.
        foreach (var id in new[] { other, Guid.CreateVersion7() })
        {
            await using var refused = await PageStream.OpenAsync(client, "customers", new { jobs = new[] { id } }, key);
            await refused.UntilAsync(() => refused.HasEnded, "end");
            Assert.Equal(["ready {\"refused\":[0]}", "end {\"reason\":\"permission\"}"], refused.Events.Select(received => received.ToString()));
        }

        object[] wrong = [new { }, new { jobs = new[] { job, other } }, new { jobs = new[] { job }, scopes = new[] { new { name = "topic", key = _key } } }, new { scopes = new[] { new { name = "topic", key = _key } } }];
        foreach (var body in wrong)
        {
            await using var refused = await PageStream.OpenAsync(client, "customers", body, key);
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        }

        await using var withoutKey = await PageStream.OpenAsync(client, "customers", new { jobs = new[] { job } });
        Assert.Equal(HttpStatusCode.Unauthorized, withoutKey.Status);
    }

    [Theory]
    [InlineData("""{"topics":["main/customers/scope/topic/x"]}""")]
    [InlineData("""{"scopes":[{"name":"topic","key":"x","topic":"y"}]}""")]
    [InlineData("""{"scopes":[{"name":"topic"}]}""")]
    [InlineData("""{"jobs":["x"]}""")]
    [InlineData("""{"jobs":["00000000-0000-0000-0000-000000000000"]}""")]
    [InlineData("""{"after":5}""")]
    [InlineData("""[]""")]
    [InlineData("""{"scopes":[null]}""")]
    public async Task A_request_in_another_form_is_invalid(string body)
    {
        using var client = World.Client(_contact);
        await using var stream = await PageStream.OpenAsync(client, "customers", JsonElement.Parse(body));
        Assert.Equal(HttpStatusCode.BadRequest, stream.Status);
    }

    [Fact]
    public async Task One_stream_follows_at_most_fifty_topics()
    {
        object[] scopes = [.. Enumerable.Range(0, 51).Select(number => new { name = "topic", key = $"{number}" })];

        Assert.Equal(400, (await World.AskAsync(_contact, scopes)).Status);
        Assert.Equal(200, (await World.AskAsync(_contact, scopes[1..])).Status);
    }

    private static string NewKey() => System.Buffers.Text.Base64Url.EncodeToString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
}
