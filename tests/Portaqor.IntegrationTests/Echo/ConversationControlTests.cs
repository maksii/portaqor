using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Echo;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Vestige;

namespace Portaqor.IntegrationTests.Echo;

public sealed class ConversationControlTests(PostgresFixture postgres)
{
    private static readonly object[] Order = [new { name = "order", key = "a" }];
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task<EchoWorld> StartAsync(ConversationOptions policy) => EchoWorld.StartAsync(postgres, register: p =>
        p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn())
            .Conversations<Comment>(1, TimeSpan.FromMinutes(1), policy).LeaveAfter(TimeSpan.Zero));

    [Fact]
    public async Task Removing_the_last_conversation_registration_does_not_stop_expiry()
    {
        await using var world = await EchoWorld.StartAsync(postgres, without: [typeof(RetentionRunner)]);
        await world.ExecuteAsync("""
            INSERT INTO portaqor.conversation_control (environment, site, scope, scope_key, id, recipients, observe, authors,
                remember, retention, ended_at, forget_at)
            VALUES ('main','customers','retired','a',gen_random_uuid(),'{}',false,false,'1 minute','1 minute',now() - interval '2 minutes',now() - interval '1 minute');
            INSERT INTO portaqor.conversation_change (environment, site, scope, scope_key, id, kind, expires_at)
            VALUES ('main','customers','retired','a',gen_random_uuid(),'Ended',now() - interval '1 minute')
            """);
        foreach (var task in world.First.Services.GetServices<IRetentionTask>().Where(task => task is ConversationSweep or ConversationChanges))
            await task.RunBatchAsync(Token);
        Assert.Equal(0L, await world.ScalarAsync("SELECT (SELECT count(*) FROM portaqor.conversation_control) + (SELECT count(*) FROM portaqor.conversation_change)"));
    }

    [Fact]
    public async Task A_worker_delivers_changes_only_for_the_environment_and_site_it_serves()
    {
        var seen = new List<ConversationAddress>();
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true, without: [typeof(RetentionRunner)], register: p =>
            p.Scope("order").WithoutRecord("test").Allow(Rule.SignedIn()).Conversations<Comment>(1, TimeSpan.FromMinutes(1),
                new ConversationOptions { OnChange = (_, change, _) => { seen.Add(change.Address); return Task.CompletedTask; } }));
        await world.ExecuteAsync("""
            INSERT INTO portaqor.conversation_change (environment, site, scope, scope_key, id, kind, expires_at)
            SELECT env, site, 'order', 'a', gen_random_uuid(), 'Ended', now() + interval '1 hour'
              FROM (VALUES ('other', 'customers'), ('main', 'partners'), ('main', 'customers')) AS targets(env, site)
            """);
        await world.First.Services.GetServices<IRetentionTask>().OfType<ConversationChanges>().Single().RunBatchAsync(Token);
        Assert.Equal(new ConversationAddress("main", "customers", "order", "a"), Assert.Single(seen));
        Assert.Equal(2L, await world.ScalarAsync("SELECT count(*) FROM portaqor.conversation_change"));
    }

    [Fact]
    public async Task Delivery_rechecks_the_policy_for_each_key_before_invoking_its_handler()
    {
        var seen = new List<string>();
        var valid = new ConversationOptions { OnChange = (_, change, _) => { seen.Add(change.Address.Key); return Task.CompletedTask; } };
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true, without: [typeof(RetentionRunner)], register: p =>
            p.Scope("order").WithoutRecord("test").Allow(Rule.SignedIn()).Conversations<Comment>(1, TimeSpan.FromMinutes(1),
                address => address.Key switch
                {
                    "disabled" => null,
                    "oversize" => valid with { KeepAtMost = 2 },
                    "impossible" => valid with { Audience = ConversationAudience.PrivateOnly, MaxViewers = 1 },
                    _ => valid,
                }));
        await world.ExecuteAsync("""
            INSERT INTO portaqor.conversation_change (environment, site, scope, scope_key, id, kind, expires_at)
            SELECT 'main', site, 'order', room, gen_random_uuid(), 'Ended', now() + interval '1 hour'
              FROM (VALUES ('customers','disabled'), ('customers','oversize'), ('customers','impossible'),
                           ('customers','enabled'), ('partners','elsewhere')) AS targets(site, room)
            """);
        await world.First.Services.GetServices<IRetentionTask>().OfType<ConversationChanges>().Single().RunBatchAsync(Token);
        Assert.Equal("enabled", Assert.Single(seen));
        Assert.Equal("elsewhere", await world.ScalarAsync("SELECT string_agg(scope_key, ',') FROM portaqor.conversation_change"));
    }

    [Fact]
    public async Task A_contradictory_selector_denies_page_and_server_actions_even_with_an_open_room()
    {
        var valid = new ConversationOptions { ResolveAuthors = true, ResolveParticipants = true, AllowServerEnd = true };
        var policy = valid;
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
            p.Scope("order").WithoutRecord("test").Allow(Rule.SignedIn()).Conversations<Comment>(1, TimeSpan.FromMinutes(1), _ => policy));
        var ada = Guid.NewGuid();
        await using var page = await world.OpenAsync(ada, Order);
        await page.UntilAsync("ready");
        using var client = world.Client(ada);
        var id = (await RequestAsync(client, "open")).GetProperty("id").GetGuid();
        await RequestAsync(client, "send", id: id);
        var control = world.System().Live.Conversations;
        var everyone = valid with { Audience = ConversationAudience.EveryoneOnly };
        foreach (var invalid in new[]
        {
            valid with { Audience = ConversationAudience.PrivateOnly, MaxViewers = 1 },
            everyone with { RequireAllRecipients = true },
            everyone with { Invitation = ConversationInvitation.JoinOnFirstUse },
            valid with { MaxViewers = 1, RequireAllRecipients = true },
            valid with { MinParticipants = 3, MaxPrivateParticipants = 2, Invitation = ConversationInvitation.JoinOnFirstUse },
        })
        {
            policy = invalid;
            await RequestAsync(client, expected: 403);
            await RequestAsync(client, "send", id: id, expected: 403);
            Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => control.AuthorsAsync("order", "a", id, Token))).Code);
            Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => control.ParticipantsAsync("order", "a", id, Token))).Code);
            Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => control.EndAsync("order", "a", id, Token))).Code);
        }
        policy = valid;
        Assert.Equal(id, (await RequestAsync(client)).GetProperty("id").GetGuid());
        Assert.Single(await control.AuthorsAsync("order", "a", id, Token));
    }

    [Fact]
    public async Task Only_the_ender_can_reopen_a_private_group_even_on_another_host()
    {
        var changes = new ConcurrentQueue<ConversationChange>();
        await using var world = await StartAsync(new ConversationOptions
        {
            CanOpen = attempt => attempt.Previous?.ContactId is not { } last || last == attempt.ContactId,
            OnChange = (_, change, _) => { changes.Enqueue(change); return Task.CompletedTask; },
        });
        var second = await world.AddInstanceAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order, on: second);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben, on: second);
        var left = (await RequestAsync(first)).GetProperty("me").GetGuid();
        var right = (await RequestAsync(other)).GetProperty("me").GetGuid();
        var id = (await RequestAsync(first, "open", [right])).GetProperty("id").GetGuid();
        await RequestAsync(other, "end", [left], id);
        await RequestAsync(first, "open", [right], expected: 403);
        var next = (await RequestAsync(other, "open", [left])).GetProperty("id").GetGuid();
        Assert.NotEqual(id, next);
        await Eventually.TrueAsync(() => Task.FromResult(changes.Count >= 3), TimeSpan.FromSeconds(15), "open and end callbacks");
        var ended = Assert.Single(changes, c => c.Kind == ConversationChangeKind.Ended);
        Assert.Equal(id, ended.Id);
        Assert.Equal(right, ended.Viewer);
        Assert.Equal(2, changes.Count(c => c.Kind == ConversationChangeKind.Opened));
    }

    [Fact]
    public async Task Author_resolution_outlives_the_visit_and_the_entry_but_never_the_room()
    {
        var changes = new ConcurrentQueue<ConversationChange>();
        await using var world = await StartAsync(new ConversationOptions
        {
            AllowServerEnd = true,
            ResolveAuthors = true,
            OnChange = (_, change, _) => { changes.Enqueue(change); return Task.CompletedTask; },
        });
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben);
        var start = await RequestAsync(first, "open");
        var id = start.GetProperty("id").GetGuid();
        var left = start.GetProperty("me").GetGuid();
        await RequestAsync(first, "send", id: id);
        await RequestAsync(other, "send", id: id);
        await a.DisposeAsync();
        var control = world.System().Live.Conversations;
        await Eventually.TrueAsync(() => Task.FromResult(changes.Any(c => c.Kind == ConversationChangeKind.Left && c.Viewer == left)),
            TimeSpan.FromSeconds(15), "departed participant");
        await Assert.ThrowsAsync<PortaqorException>(() => control.ParticipantsAsync("order", "a", id, Token));
        Assert.Equal(ada, (await control.AuthorsAsync("order", new ScopeKey("a"), id, Token))[left]);
        Assert.Empty(await control.AuthorsAsync("order", new ScopeKey("b"), id, Token));
        await control.EndAsync("order", new ScopeKey("a"), id, Token);
        Assert.Empty(await control.AuthorsAsync("order", new ScopeKey("a"), id, Token));
        Assert.Equal(JsonValueKind.Null, (await RequestAsync(other)).GetProperty("id").ValueKind);
        var fresh = (await RequestAsync(other, "open")).GetProperty("id").GetGuid();
        await control.EndAsync("order", new ScopeKey("a"), id, Token);
        Assert.Equal(fresh, (await RequestAsync(other)).GetProperty("id").GetGuid());
        await control.EndAsync("order", new ScopeKey("a"), null, Token);
        await Eventually.TrueAsync(() => Task.FromResult(changes.Count(c => c.Kind == ConversationChangeKind.Server) == 2),
            TimeSpan.FromSeconds(15), "server end");
    }

    [Fact]
    public async Task Switching_identity_or_observation_policies_does_not_reuse_an_active_room()
    {
        var plain = new ConversationOptions();
        var current = plain;
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
            p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn())
                .Conversations<Comment>(3, TimeSpan.FromMinutes(1), _ => current));
        var ada = Guid.NewGuid();
        await using var page = await world.OpenAsync(ada, Order);
        await page.UntilAsync("ready");
        using var client = world.Client(ada);
        var original = (await RequestAsync(client, "open")).GetProperty("id").GetGuid();
        await RequestAsync(client, "send", id: original);
        var rooms = new HashSet<Guid> { original };
        foreach (var policy in new[]
        {
            plain with { ResolveParticipants = true },
            plain with { ResolveAuthors = true },
            plain with { OnChange = (_, _, _) => Task.CompletedTask },
        })
        {
            current = policy;
            Assert.Equal(JsonValueKind.Null, (await RequestAsync(client)).GetProperty("id").ValueKind);
            await RequestAsync(client, "send", id: original, expected: 409);
            var id = (await RequestAsync(client, "open")).GetProperty("id").GetGuid();
            Assert.True(rooms.Add(id));
            await RequestAsync(client, "send", id: id);
            current = plain;
            await RequestAsync(client, "send", id: id, expected: 409);
            Assert.Equal(original, (await RequestAsync(client)).GetProperty("id").GetGuid());
        }
        Assert.Equal(1L, await world.ScalarAsync("SELECT count(*) FROM portaqor.conversation_participant"));
        Assert.Equal(1L, await world.ScalarAsync("SELECT count(*) FROM portaqor.conversation_author"));
    }

    [Fact]
    public async Task Repeated_sends_record_each_participating_visit_only_once()
    {
        await using var world = await StartAsync(new ConversationOptions { ResolveParticipants = true });
        // Count attempted inserts too. A uniqueness check still costs work for every existing reader.
        await world.ExecuteAsync("""
            CREATE SEQUENCE participant_attempts;
            CREATE FUNCTION count_attempt() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM nextval('participant_attempts');
                RETURN NEW;
            END
            $$;
            CREATE TRIGGER count_attempt BEFORE INSERT ON portaqor.conversation_participant
                FOR EACH ROW EXECUTE FUNCTION count_attempt()
            """);
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben);
        var id = (await RequestAsync(first, "open")).GetProperty("id").GetGuid();
        await RequestAsync(other);
        for (var i = 0; i < 10; i++) await RequestAsync(first, "send", id: id);
        var people = await world.System().Live.Conversations.ParticipantsAsync("order", "a", id, Token);
        Assert.Equivalent(new[] { ada, ben }, people.Values, strict: true);
        Assert.Equal(2L, await world.ScalarAsync("SELECT last_value FROM participant_attempts"));
    }

    [Fact]
    public async Task A_departed_reader_is_resolvable_only_with_explicit_participant_permission()
    {
        await using var world = await StartAsync(new ConversationOptions { AllowServerEnd = true, ResolveParticipants = true });
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        var b = await world.OpenAsync(ben, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben);
        var id = (await RequestAsync(first, "open")).GetProperty("id").GetGuid();
        var control = world.System().Live.Conversations;
        Assert.Single(await control.ParticipantsAsync("order", "a", id, Token));
        var visit = (await RequestAsync(other)).GetProperty("me").GetGuid();
        await b.DisposeAsync();
        Assert.Equal(ben, (await control.ParticipantsAsync("order", "a", id, Token))[visit]);
        Assert.Empty(await control.ParticipantsAsync("order", "b", id, Token));
        await Assert.ThrowsAsync<PortaqorException>(() => control.AuthorsAsync("order", "a", id, Token));
        await control.EndAsync("order", "a", id, Token);
        Assert.Empty(await control.ParticipantsAsync("order", "a", id, Token));
    }

    [Fact]
    public async Task Server_actions_are_separate_opt_ins_and_do_not_create_author_records_by_default()
    {
        await using var world = await StartAsync(new ConversationOptions());
        var ada = Guid.NewGuid();
        await using var page = await world.OpenAsync(ada, Order);
        await page.UntilAsync("ready");
        using var client = world.Client(ada);
        var id = (await RequestAsync(client, "open")).GetProperty("id").GetGuid();
        await RequestAsync(client, "send", id: id);
        var control = world.System().Live.Conversations;
        var end = await Assert.ThrowsAsync<PortaqorException>(() => control.EndAsync("order", "a", id, Token));
        Assert.Equal(ErrorCode.Denied, end.Code);
        var read = await Assert.ThrowsAsync<PortaqorException>(() => control.AuthorsAsync("order", "a", id, Token));
        Assert.Equal(ErrorCode.Denied, read.Code);
        Assert.Equal(id, (await RequestAsync(client)).GetProperty("id").GetGuid());
        Assert.Equal(0L, await world.ScalarAsync("SELECT (SELECT count(*) FROM portaqor.conversation_author) + (SELECT count(*) FROM portaqor.conversation_control) + (SELECT count(*) FROM portaqor.conversation_change)"));
    }

    [Fact]
    public async Task An_incoming_event_can_close_all_rooms_on_a_record_after_the_record_locks()
    {
        const string Key = "test-events-0123456789-0123456789-0123456789";
        var settings = new Dictionary<string, string?>
        {
            ["Portaqor:Callers:erp:KeyHashes"] = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key)))}",
        };
        await using var world = await EchoWorld.StartAsync(postgres, settings, oneSite: true, register: p =>
        {
            p.Scope("order").WithoutRecord("An order.").Allow(Rule.SignedIn())
                .Conversations<Comment>(3, TimeSpan.FromMinutes(1), new ConversationOptions { AllowServerEnd = true });
            p.Caller("erp", CallerSignIn.ApiKey("X-Key")).Event<Rift.OrderChanged>("order.locked").EventId(change => change.EventId)
                .Handle((context, change, token) => context.Live.Conversations.EndAsync("order", change.Number, null, token));
        });
        var ada = Guid.NewGuid();
        await using var page = await world.OpenAsync(ada, Order);
        await page.UntilAsync("ready");
        using var client = world.Client(ada);
        await RequestAsync(client, "open");
        Assert.Equal(1L, await world.ScalarAsync("SELECT count(*) FROM portaqor.conversation"));
        using var service = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = world.First.Url };
        service.DefaultRequestHeaders.Add("X-Key", Key);
        using var response = await service.PostAsJsonAsync("/v1/hooks/erp/order.locked", new { number = "a", eventId = "locked" }, Token);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        await Eventually.TrueAsync(async () => (long)(await world.ScalarAsync("SELECT count(*) FROM portaqor.conversation"))! == 0,
            TimeSpan.FromSeconds(15), "ending a room through the worker");
        Assert.Equal(JsonValueKind.Null, (await RequestAsync(client)).GetProperty("id").ValueKind);
    }

    [Theory]
    [InlineData(ConversationChangeKind.Idle)]
    [InlineData(ConversationChangeKind.Empty)]
    [InlineData(ConversationChangeKind.Erased)]
    public async Task Every_automatic_end_clears_consent_even_after_a_callback_failure(ConversationChangeKind kind)
    {
        var consent = new ConcurrentDictionary<Guid, bool>();
        var attempts = 0;
        await using var world = await StartAsync(new ConversationOptions
        {
            OnChange = (_, change, _) =>
            {
                if (change.Kind == ConversationChangeKind.Opened) consent[change.Id] = true;
                if (change.Kind == kind)
                {
                    if (Interlocked.Increment(ref attempts) == 1) throw new InvalidOperationException("Temporary failure");
                    consent.TryRemove(change.Id, out _);
                }
                return Task.CompletedTask;
            },
        });
        var ada = Guid.NewGuid();
        var page = await world.OpenAsync(ada, Order);
        await using var remaining = kind == ConversationChangeKind.Empty ? null : page;
        await page.UntilAsync("ready");
        using var client = world.Client(ada);
        var id = (await RequestAsync(client, "open")).GetProperty("id").GetGuid();
        await Eventually.TrueAsync(() => Task.FromResult(consent.ContainsKey(id)), TimeSpan.FromSeconds(15), "open consent");
        if (kind == ConversationChangeKind.Idle)
            await world.ExecuteAsync("UPDATE portaqor.conversation SET expires_at = now() - interval '1 minute'");
        else if (kind == ConversationChangeKind.Empty)
            await page.DisposeAsync();
        else
            await world.First.Services.GetRequiredService<ContactData>().EraseAsync(AuditEntry.ForCommand("main", null, "contact.erase"), ada, _ => { }, Token);
        await Eventually.TrueAsync(() => Task.FromResult(!consent.ContainsKey(id)), TimeSpan.FromSeconds(20), "close consent");
        Assert.Equal(2, attempts);
    }

    private static async Task<JsonElement> RequestAsync(HttpClient client, string action = "read", Guid[]? viewers = null, Guid? id = null, int expected = 200)
    {
        Guid? request = action == "send" ? Guid.NewGuid() : null;
        var data = action == "send" ? new { text = "test" } : null;
        using var response = await client.PostAsJsonAsync("/v1/customers/conversation", new { scope = "order", key = "a", action, viewers, id, request, data }, Token);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.True((int)response.StatusCode == expected, $"{response.StatusCode} for {action}, wanted {expected}: {body}");
        return body;
    }
}
