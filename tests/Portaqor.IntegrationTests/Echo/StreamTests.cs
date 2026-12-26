using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Echo;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>What a page gets from one instance, with exact bytes.</summary>
public sealed partial class StreamTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.CreateVersion7();
    private static readonly Guid Bram = Guid.CreateVersion7();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_event_has_exactly_the_documented_content()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        var (record, job) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        world.Rules.AddJob(job, "customers", Ada);
        await using var stream = await world.OpenAsync(Ada, [new { name = "case", key = record }, new { name = "topic", key = "a" }], [job]);
        await stream.UntilAsync("ready");
        var live = world.Call(Ada).Live;

        await live.ChangedAsync("case", record, Token);
        await live.SendAsync<Comment>("case", record, new CommentWithSecret("Zoë\nline", "hidden"), Token);
        await live.SendToContactAsync(Ada, new Greeting("hello"), Token);
        await world.Call(Ada).State.SetAsync("presence", "a", "ada", new Presence("typing"), Token);
        // As the statements of Traverse write it, with a member that pages do not get.
        await world.ExecuteAsync(
            $$"""
            INSERT INTO portaqor.event (environment, site, topic, kind, subject, revision, contact_id, payload)
            VALUES ('main', 'customers', 'main/customers/job/{{job}}', 'job', '{{job}}', 7, '{{Ada}}', '{"step": "Half", "state": "running", "percent": 50, "input": "approval"}'),
                   ('main', 'customers', 'main/customers/job/{{job}}', 'job', '{{job}}', 8, '{{Ada}}', '{"step": null, "state": "failed", "percent": null}'),
                   ('main', 'customers', 'main/customers/job/{{job}}', 'of-the-future', '{{job}}', 9, '{{Ada}}', '{}')
            """);

        await stream.ShowsAsync(
            $$"""changed {"scope":"case","key":"{{record}}"}""",
            $$$"""message {"type":"comment.added","scope":"case","key":"{{{record}}}","data":{"text": "Zoë\nline", "number": 0}}""",
            """message {"type":"greeting","data":{"text": "hello"}}""",
            """state {"name":"presence","scope":"topic","key":"a"}""",
            $$"""job {"id":"{{job}}","state":"running","version":7,"percent":50,"step":"Half"}""",
            $$"""job {"id":"{{job}}","state":"failed","version":8}""");
        Assert.Equal("""{"refused":[]}""", stream.Events[0].Data);
        Assert.All(stream.Events, received => Assert.Matches(PositionForm(), received.Id));
        Assert.StartsWith($"id: {stream.Events[0].Id}\nevent: ready\ndata: {{\"refused\":[]}}\n\nid: {stream.Events[1].Id}\nevent: changed\n", stream.Raw, StringComparison.Ordinal);
        Assert.Equal("text/event-stream", stream.ContentType);
        Assert.Equal("no-store, no-transform", string.Join(", ", stream.Headers.GetValues("Cache-Control")));
        Assert.Equal("no", Assert.Single(stream.Headers.GetValues("X-Accel-Buffering")));
    }

    /// <summary>A browser opens at most six connections of HTTP/1.1 to one address. With HTTP/2 all tabs share one.</summary>
    [Fact]
    public async Task Ten_streams_share_one_connection_of_HTTP_2()
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true, services: services =>
            services.Configure<KestrelServerOptions>(kestrel => kestrel.ConfigureEndpointDefaults(endpoint => endpoint.Protocols = HttpProtocols.Http2)));
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, EnableMultipleHttp2Connections = false })
        {
            BaseAddress = world.First.Url, DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using var page = world.Client(Ada);
        foreach (var (name, values) in page.DefaultRequestHeaders) client.DefaultRequestHeaders.Add(name, values);
        var tabs = new List<PageStream>();
        for (var tab = 0; tab < 10; tab++) tabs.Add(await world.OpenAsync(Ada, [new { name = "topic", key = "a" }], client: client));
        foreach (var tab in tabs) await tab.UntilAsync("ready");
        Assert.All(tabs, tab => Assert.Equal(HttpVersion.Version20, tab.Version));

        // The end of one tab must not touch the others.
        await tabs[0].DisposeAsync();
        await world.ChangeAsync("a");
        foreach (var tab in tabs[1..]) await tab.ShowsAsync("""changed {"scope":"topic","key":"a"}""");
        await Eventually.TrueAsync(() => world.First.Services.GetRequiredService<LiveStreams>().Count == 9);

        var stopping = world.First.StopAsync();
        foreach (var tab in tabs[1..])
        {
            await tab.UntilAsync(() => tab.HasEnded, "end");
            Assert.Equal("""end {"reason":"restart"}""", tab.Events[^1].ToString());
            await tab.DisposeAsync();
        }

        await stopping;
    }

    [GeneratedRegex(@"\A[0-9a-f]{8}\.\d+\.\d+\z")]
    private static partial Regex PositionForm();
}
