using System.Net;
using System.Net.WebSockets;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Echo;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>The real JavaScript client using Microsoft's SignalR SDK over a local WebSocket.</summary>
public sealed class SignalRTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Only_a_direct_WebSocket_from_a_listed_origin_can_open_the_optional_hub()
    {
        await using (var ordinary = await EchoWorld.StartAsync(postgres, oneSite: true))
        {
            using var absent = await ConnectAsync(ordinary, ordinary.First.Site.Portal.Url);
            Assert.NotEqual(HttpStatusCode.SwitchingProtocols, absent.HttpStatusCode);
        }

        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true, services: Enable);
        using var page = world.Client(null);
        using var negotiation = await page.PostAsync("/v1/signalr/negotiate?negotiateVersion=1", null, Token);
        Assert.Equal(HttpStatusCode.BadRequest, negotiation.StatusCode);
        using var parameters = await ConnectAsync(world, world.First.Site.Portal.Url, "?extra=true");
        Assert.Equal(HttpStatusCode.BadRequest, parameters.HttpStatusCode);
        using var refused = await ConnectAsync(world, new Uri("https://unlisted.example"));
        Assert.Equal(HttpStatusCode.Forbidden, refused.HttpStatusCode);
        using var allowed = await ConnectAsync(world, world.First.Site.Portal.Url);
        Assert.Equal(HttpStatusCode.SwitchingProtocols, allowed.HttpStatusCode);
    }

    private static async Task<ClientWebSocket> ConnectAsync(EchoWorld world, Uri origin, string query = "")
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Origin", origin.GetLeftPart(UriPartial.Authority));
        var url = new UriBuilder(world.First.Url) { Scheme = "ws", Path = "/v1/signalr", Query = query };
        try
        {
            await socket.ConnectAsync(url.Uri, Token);
        }
        catch (WebSocketException) when ((int)socket.HttpStatusCode >= 400)
        {
            // A refused upgrade carries the HTTP status.
        }

        return socket;
    }

    [Fact]
    public async Task Both_transports_receive_the_same_events_and_release_their_places()
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true, services: Enable);
        var contact = Guid.CreateVersion7();
        var streams = world.First.Services.GetRequiredService<LiveStreams>();
        await using (var web = Start(world, contact))
        await using (var stream = await world.OpenAsync(contact, [new { name = "topic", key = "a" }]))
        {
            await web.UntilAsync("[\"ready\"]");
            await stream.UntilAsync("ready");
            Assert.Equal(2, streams.Count);
            await world.ChangeAsync("a");
            await web.UntilAsync("[\"changed\",\"a\"]");
            await stream.UntilAsync("changed");
            await world.System().Live.SendToContactAsync(contact, new Greeting("hello"), Token);
            await web.UntilAsync("[\"message\",\"greeting\",{\"text\":\"hello\"}]");
            await stream.UntilAsync("message");
            Assert.Contains("[\"mode\",\"live\"]", web.Lines);
            Assert.DoesNotContain("[\"mode\",\"polling\"]", web.Lines);
        }

        await Eventually.TrueAsync(() => streams.Count == 0);
    }

    [Fact]
    public async Task A_message_in_the_gap_is_replayed_once_and_a_split_character_stays_whole()
    {
        var gap = new ReconnectGate();
        await using var world = await EchoWorld.StartAsync(postgres,
            new() { ["Portaqor:Live:StreamDuration"] = "00:00:01" }, oneSite: true,
            services: services => services.AddPortaqorSignalR().AddHubOptions<EventsHub>(options => options.AddFilter(gap)));
        var contact = Guid.CreateVersion7();
        await using var page = Start(world, contact);
        var streams = world.First.Services.GetRequiredService<LiveStreams>();
        var text = string.Concat(Enumerable.Repeat("茶🍵", 3000));
        try
        {
            await page.UntilAsync("[\"ready\"]");
            await gap.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await Eventually.TrueAsync(() => streams.Count == 0);
            var before = streams.State!.Position;
            await world.System().Live.SendToContactAsync(contact, new Greeting(text), Token);
            await Eventually.TrueAsync(() => streams.State.Position > before);
        }
        finally
        {
            gap.Resume.TrySetResult();
        }

        var expected = $$"""["message","greeting",{"text":"{{text}}"}]""";
        await page.UntilAsync(expected);
        await world.ChangeAsync("b");
        await page.UntilAsync("[\"changed\",\"b\"]");
        Assert.Single(page.Lines, expected);
        Assert.DoesNotContain("[\"reset\"]", page.Lines);
    }

    private sealed class ReconnectGate : IHubFilter
    {
        private int _opened;
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
        {
            if (Interlocked.Increment(ref _opened) > 1)
            {
                Waiting.TrySetResult();
                await Resume.Task.WaitAsync(context.Context.ConnectionAborted);
            }

            await next(context);
        }
    }

    [Fact]
    public async Task Reopening_checks_the_scope_and_contact_again()
    {
        await using var world = await EchoWorld.StartAsync(postgres,
            new() { ["Portaqor:Live:StreamDuration"] = "00:00:01" }, oneSite: true, services: Enable);
        var contact = Guid.CreateVersion7();
        await using var page = Start(world, contact);
        await page.UntilAsync("[\"ready\"]");
        world.Rules.Refuse(contact, "topic/a");
        await page.UntilAsync("[\"refused\",[{\"name\":\"topic\",\"key\":\"a\"}]]");
        await world.ChangeAsync("a");
        await world.ChangeAsync("b");
        await page.UntilAsync("[\"changed\",\"b\"]");
        Assert.DoesNotContain("[\"changed\",\"a\"]", page.Lines);
        Assert.DoesNotContain("[\"reset\"]", page.Lines);
        Assert.True(world.Rules.Questions.Count >= 2);
        world.Rules.Refuse(contact);
        await page.UntilAsync("[\"end\",\"denied\"]");
    }

    private static LivePage Start(EchoWorld world, Guid contact)
    {
        var portal = world.First.Site.Portal;
        return LivePage.Start(new LivePageSettings(world.First.Url, "customers", portal.Url, portal.ClientId, portal.SignIn(new PortalContact(contact)))
        {
            SignalR = true,
            Scopes = [new { name = "topic", key = "a" }, new { name = "topic", key = "b" }],
        });
    }

    private static void Enable(IServiceCollection services) => services.AddPortaqorSignalR();
}
