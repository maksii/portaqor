using Npgsql;
using Portaqor.Echo;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

public sealed class PrivateStateTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly object[] Order = [new { name = "order", key = "a" }];

    private static void Register(PortaqorBuilder p)
    {
        p.Scope("order").WithoutRecord("A form.").Allow(Rule.SignedIn()).TrackPresence(includeContactIds: true).Details<Typing>().LeaveAfter(TimeSpan.FromSeconds(2));
        p.State<Presence>("note", "order", TimeSpan.FromMinutes(5), durable: false);
        p.State<Presence>("stored", "order", TimeSpan.FromMinutes(5));
        p.State<Presence>("together", "order").EndsWithPresence();
        p.State<Presence>("ephemeral-together", "order", durable: false).EndsWithPresence();
        p.ServerState<Presence>("internal", TimeSpan.FromMinutes(1), durable: false);
    }

    [Theory]
    [InlineData("note")]
    [InlineData("stored")]
    public async Task Private_changes_reach_only_the_audience_across_instances_including_updates_clear_and_replay(string name)
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: Register);
        var second = await world.AddInstanceAsync();
        var (ada, ben, third) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        world.Rules.Roles[ben] = ["A"];
        world.Rules.Roles[third] = ["a"];
        await using var reader = await world.OpenAsync(ada, Order, on: second);
        await using var excluded = await world.OpenAsync(third, Order, on: second);
        await reader.UntilAsync("ready");
        await excluded.UntilAsync("ready");
        var before = reader.Position;
        var state = world.System().State;
        var audience = new LiveAudience(["A"], [ada]);
        await state.SetAsync(name, "a", "one", new Presence("secret"), audience, Token);
        // Even a row with a null payload transfers the entry name and incurs a visit check for a hidden recipient.
        var sql = name == "stored" ? SharedState.Read.Durable : SharedState.Read.Temporary;
        Assert.Equal(0L, await world.ScalarAsync($"SELECT count(*) FROM ({sql}) rows",
            Parameters.Text("main"), Parameters.Texts(["customers"]), Parameters.Text(name), Parameters.Text("order/a"),
            new NpgsqlParameter<bool> { TypedValue = false }, Parameters.Id(third), Parameters.Texts(["a"]), new NpgsqlParameter<bool> { TypedValue = false }));
        await reader.UntilAsync("state");
        Assert.Empty(await world.Call(third, second).State.GetAsync<Presence>(name, "a", Token));
        Assert.Single(await state.GetAsync<Presence>(name, "a", Token));
        Assert.Single(await world.Call(ben, second).State.GetAsync<Presence>(name, "a", Token));
        Assert.Single(await world.Call(ada).State.GetAsync<Presence>(name, "a", Token));
        var denied = await Assert.ThrowsAsync<PortaqorException>(() => world.Call(third).State.UpdateAsync<Presence>(name, "a", "one", _ => throw new InvalidOperationException(), Token));
        Assert.Equal(ErrorCode.Denied, denied.Code);
        await world.Call(ada).State.UpdateAsync<Presence>(name, "a", "one", old => new(old!.Status + "!"), Token);
        await state.SetAsync(name, "a", "two", new Presence("secret"), audience, Token);
        await state.ClearAsync(name, "a", Token);
        await world.System().Live.ChangedAsync("order", "a", Token);
        await excluded.UntilAsync("changed");
        await reader.UntilAsync("changed");
        Assert.Empty(await state.GetAsync<Presence>(name, "a", Token));
        Assert.DoesNotContain(excluded.Events, item => item.Event == "state");
        var hints = reader.Events.Where(item => item.Event == "state").ToArray();
        Assert.Equal(4, hints.Length);
        Assert.All(hints, item => Assert.Equal($$"""{"name":"{{name}}","scope":"order","key":"a"}""", item.Data));
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE payload IS NOT NULL"));
        Assert.Equal(4, await ReplayAsync(ben));
        Assert.Equal(0, await ReplayAsync(third));
        world.Rules.Roles[ben] = [];
        Assert.Equal(0, await ReplayAsync(ben));
        world.Rules.Refuse(ada, "order/a");
        Assert.Equal(0, await ReplayAsync(ada));

        async Task<int> ReplayAsync(Guid who) => (await world.AskAsync(who, Order, after: before, on: second)).Body.GetProperty("events").EnumerateArray()
            .Count(item => item.GetProperty("data").TryGetProperty("name", out _));
    }

    [Fact]
    public async Task Unlogged_statements_stay_on_the_same_storage_across_multi_site_claims_updates_and_removals()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: Register);
        var state = world.System("customers", "partners").State;
        var note = new Presence("one");
        Assert.True(await state.TrySetAsync("note", "a", "lock", note, Token));
        await state.UpdateAsync<Presence>("note", "a", "added", _ => note, Token);
        await state.UpdateAsync<Presence>("note", "a", "added", old => new(old!.Status + "!"), Token);
        await state.AppendAsync("note", "a", note, 2, Token);
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.shared_state"));
        Assert.Equal(6L, await world.ScalarAsync("SELECT count(*) FROM portaqor.ephemeral_state"));
        Assert.Equal("one!", (await world.System("partners").State.GetAsync<Presence>("note", "a", Token))["added"].Status);
        await state.UpdateAsync<Presence>("note", "a", "added", _ => null, Token);
        await state.RemoveAsync("note", "a", "lock", Token);
        Assert.Equal(2L, await world.ScalarAsync("SELECT count(*) FROM portaqor.ephemeral_state"));
        await state.ClearAsync("note", "a", Token);
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.ephemeral_state"));
    }

    [Fact]
    public async Task Removal_expiry_and_conditional_writes_preserve_the_recipient_filter()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: Register);
        var (ada, third) = (Guid.NewGuid(), Guid.NewGuid());
        var state = world.Call(ada).State;
        var audience = new LiveAudience(contacts: [ada]);
        await using var included = await world.OpenAsync(ada, Order);
        await using var excluded = await world.OpenAsync(third, Order);
        await included.UntilAsync("ready");
        await excluded.UntilAsync("ready");
        foreach (var name in new[] { "note", "stored" })
        {
            await state.SetAsync(name, "a", "one", new Presence("secret"), audience, Token);
            Assert.False(await state.TrySetAsync(name, "a", "one", new Presence("secret"), Token));
            await state.RemoveAsync(name, "a", "one", Token);
            await state.SetAsync(name, "a", "one", new Presence("secret"), audience, Token);
            await state.UpdateAsync<Presence>(name, "a", "one", _ => null, Token);
            await state.SetAsync(name, "a", "one", new Presence("secret"), audience, Token);
        }

        await world.ExecuteAsync("UPDATE portaqor.shared_state SET expires_at = now(); UPDATE portaqor.ephemeral_state SET expires_at = now()");
        await world.SweepAsync();
        await world.System().Live.ChangedAsync("order", "a", Token);
        await included.UntilAsync("changed");
        await excluded.UntilAsync("changed");
        Assert.Equal(12, included.Events.Count(item => item.Event == "state"));
        Assert.DoesNotContain(excluded.Events, item => item.Event == "state");
    }

    [Fact]
    public async Task A_change_of_audience_cannot_leave_two_entries_or_expose_one_to_an_older_reader()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: Register);
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        var state = world.System().State;
        await state.SetAsync("stored", "a", "one", new Presence("before"), Token);
        await state.SetAsync("stored", "a", "one", new Presence("secret"), new LiveAudience(contacts: [ada]), Token);
        // An older host knows only the unprefixed key. Its expiry hint for the reserved key has no address a page can follow.
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.shared_state WHERE name = 'stored' AND scope_key = 'order/a'"));
        Assert.Single(await state.GetAsync<Presence>("stored", "a", Token));
        await state.SetAsync("stored", "a", "one", new Presence("secret"), new LiveAudience(contacts: [ben]), Token);
        Assert.Empty(await world.Call(ada).State.GetAsync<Presence>("stored", "a", Token));
        Assert.Single(await world.Call(ben).State.GetAsync<Presence>("stored", "a", Token));
        await state.SetAsync("stored", "a", "one", new Presence("after"), Token);
        Assert.Equal(1L, await world.ScalarAsync("SELECT count(*) FROM portaqor.shared_state"));
        Assert.Equal("after", Assert.Single(await world.Call(ada).State.GetAsync<Presence>("stored", "a", Token)).Value.Status);
    }

    [Fact]
    public async Task Erasure_removes_the_sole_recipient_and_narrows_mixed_audiences_without_broadcasting()
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true, register: Register);
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var name in new[] { "note", "stored" })
        {
            await world.System().State.SetAsync(name, "a", "one", new Presence("secret"), new LiveAudience(contacts: [ada]), Token);
            await world.System().State.SetAsync(name, "a", "two", new Presence("kept"), new LiveAudience(contacts: [ada, ben]), Token);
        }

        await using var command = await Product.BuildAsync(postgres, Register, new() { Database = world.Database, Sites = world.First.Sites });
        var (code, output) = await command.RunAsync("contact", "erase", $"{ada}");
        Assert.True(code == 0, output);
        foreach (var name in new[] { "note", "stored" })
        {
            Assert.Equal("two", Assert.Single(await world.System().State.GetAsync<Presence>(name, "a", Token)).Key);
            Assert.Equal("two", Assert.Single(await world.Call(ben).State.GetAsync<Presence>(name, "a", Token)).Key);
            Assert.Empty(await world.Call(ada).State.GetAsync<Presence>(name, "a", Token));
        }

        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE state_audience IS NOT NULL"));
    }

    [Fact]
    public async Task Naming_somebody_does_not_export_the_private_address_and_erasure_recognizes_contact_keys()
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true, register: Register);
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        var state = world.System().State;
        foreach (var name in new[] { "note", "stored" })
        {
            await state.SetAsync(name, "private-order", "private-entry", new Presence("private-value"), new LiveAudience(contacts: [ada]), Token);
            await state.SetAsync(name, $"a-{ada:N}".ToUpperInvariant(), "key", new Presence("other"), Token);
            await state.SetAsync(name, "b", $"a-{ada:D}".ToUpperInvariant(), new Presence("other"), Token);
            await state.SetAsync(name, $"a-{ben:N}", "key", new Presence("kept"), Token);
        }

        await using var command = await Product.BuildAsync(postgres, Register, new() { Database = world.Database, Sites = world.First.Sites });
        var (code, output) = await command.RunAsync("contact", "export", $"{ada}");
        Assert.True(code == 0, output);
        foreach (var hidden in new[] { "private-order", "private-entry", "private-value" }) Assert.DoesNotContain(hidden, output, StringComparison.Ordinal);
        (code, output) = await command.RunAsync("contact", "erase", $"{ada}");
        Assert.True(code == 0, output);
        Assert.Equal(1L, await world.ScalarAsync("SELECT count(*) FROM portaqor.shared_state"));
        Assert.Equal(1L, await world.ScalarAsync("SELECT count(*) FROM portaqor.ephemeral_state"));
        Assert.Equal(0L, await world.ScalarAsync($"SELECT count(*) FROM portaqor.event WHERE lower(topic) LIKE '%{ada:N}%'"));
    }

    [Fact]
    public async Task A_private_registration_limits_writes_includes_the_author_and_is_silent_even_at_expiry()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
        {
            p.State<Presence>("private", "topic", new StateOptions
            {
                RequireAudience = true, AllowRoleAudience = false, IncludeAuthor = true, AnnounceChanges = false,
                MaxValueBytes = 64, ExpiresAfter = TimeSpan.FromMinutes(1), Durable = false,
            });
            p.ServerState<Presence>("buffer", new StateOptions { MaxKept = 2 });
        });
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        var state = world.Call(ada).State;
        var note = new Presence("here");
        var toBen = new LiveAudience(contacts: [ben]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => state.SetAsync("private", "a", "one", note, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => state.TrySetAsync("private", "a", "one", note, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => state.AppendAsync("private", "a", note, 1, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => state.UpdateAsync<Presence>("private", "a", "one", _ => note, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => state.SetAsync("private", "a", "one", note, new LiveAudience(["A"]), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => state.SetAsync("private", "a", "one", new Presence(new string('a', 65)), toBen, Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => state.AppendAsync("buffer", "a", note, 3, Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => state.SetAsync("private", "a", "one", note, new StateWriteOptions(TimeSpan.FromMinutes(2), toBen), Token));
        await state.SetAsync("private", "a", "one", note, new StateWriteOptions(TimeSpan.FromSeconds(7), toBen), Token);
        Assert.True(Assert.IsType<bool>(await world.ScalarAsync("SELECT expires_at <= now() + interval '7 seconds' FROM portaqor.ephemeral_state WHERE name = 'private'")));
        Assert.Single(await state.GetAsync<Presence>("private", "a", Token));
        Assert.Single(await world.Call(ben).State.GetAsync<Presence>("private", "a", Token));
        Assert.Empty(await world.Call(Guid.NewGuid()).State.GetAsync<Presence>("private", "a", Token));
        await state.UpdateAsync<Presence>("private", "a", "one", _ => new Presence("changed"), Token);
        await state.ClearAsync("private", "a", Token);
        await state.SetAsync("private", "a", "one", note, toBen, Token);
        await world.ExecuteAsync("UPDATE portaqor.ephemeral_state SET expires_at = now()");
        await world.SweepAsync();
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.ephemeral_state WHERE name = 'private'"));
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE subject = 'private'"));
    }

    [Fact]
    public async Task Server_only_state_has_no_page_topic_or_events_and_expires_silently()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: Register);
        var state = world.Call(Guid.NewGuid()).State;
        await state.SetAsync("internal", "a", "one", new Presence("secret"), Token);
        await state.AppendAsync("internal", "a", new Presence("second"), 2, Token);
        Assert.True(await state.TrySetAsync("internal", "a", "owned", new Presence("third"), Token));
        Assert.Equal(3, (await state.GetAsync<Presence>("internal", "a", Token)).Count);
        Assert.Single((await world.AskAsync(Guid.NewGuid(), [new { name = "internal", key = "a" }])).Body.GetProperty("refused").EnumerateArray());
        await world.ExecuteAsync("UPDATE portaqor.ephemeral_state SET expires_at = now() - interval '1 second'");
        await world.SweepAsync();
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.ephemeral_state"));
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE subject = 'internal'"));
    }

    [Fact]
    public async Task A_reference_and_sharing_survive_reload_but_neither_survives_the_last_tab_of_either_party()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: Register);
        var second = await world.AddInstanceAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var first = await world.OpenAsync(ada, Order);
        await first.UntilAsync("ready");
        var call = world.Call(ada);
        var presence = call.Live.Presence;
        var page = await world.OpenAsync(ben, Order);
        await page.UntilAsync("ready");
        var reference = await ReferenceAsync();
        Assert.NotEqual(ben, reference);
        var audience = await presence.AudienceAsync("order", "a", [reference], Token);
        Assert.Equal([ben], audience.Contacts);
        await Assert.ThrowsAsync<PortaqorException>(() => presence.AudienceAsync("order", "b", [reference], Token));
        await call.State.SetAsync("together", "a", "phone", new Presence("shared"), audience, Token);
        await page.DisposeAsync();
        await Task.Delay(500, Token);
        page = await world.OpenAsync(ben, Order, on: second);
        await page.UntilAsync("ready");
        await Task.Delay(2400, Token);
        Assert.Equal(reference, await ReferenceAsync());
        Assert.Single(await world.Call(ben, second).State.GetAsync<Presence>("together", "a", Token));
        await page.DisposeAsync();
        await Eventually.TrueAsync(async () => (await world.System().State.GetAsync<Presence>("together", "a", Token)).Count == 0, TimeSpan.FromSeconds(6));
        await using var again = await world.OpenAsync(ben, Order);
        await again.UntilAsync("ready");
        Assert.NotEqual(reference, await ReferenceAsync());
        await Assert.ThrowsAsync<PortaqorException>(() => presence.AudienceAsync("order", "a", [reference], Token));
        Assert.Empty(await world.System().State.GetAsync<Presence>("together", "a", Token));
        await world.SweepAsync();
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.shared_state WHERE name = 'together'"));

        async Task<Guid> ReferenceAsync() => (await presence.ViewersAsync<Typing>("order", "a", new(), Token)).Items.Single(item => item.ContactId == ben).Ref;
    }

    [Theory]
    [InlineData("together")]
    [InlineData("ephemeral-together")]
    public async Task Every_contact_updating_a_presence_entry_needs_a_visit_and_ends_the_entry_on_departure(string name)
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true, register: Register);
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var first = await world.OpenAsync(ada, Order);
        await first.UntilAsync("ready");
        var author = world.Call(ada).State;
        var editor = world.Call(ben).State;
        await author.SetAsync(name, "a", "one", new Presence("original"), Token);
        var absent = await Assert.ThrowsAsync<PortaqorException>(() => editor.UpdateAsync<Presence>(name, "a", "one", _ => new("absent"), Token));
        Assert.Equal(ErrorCode.Conflict, absent.Code);
        Assert.Equal("original", Assert.Single(await author.GetAsync<Presence>(name, "a", Token)).Value.Status);

        var second = await world.OpenAsync(ben, Order);
        await second.UntilAsync("ready");
        await editor.UpdateAsync<Presence>(name, "a", "one", _ => new("edited"), Token);
        // Renewing again does not forget the editor, and a system update needs no visit.
        await author.UpdateAsync<Presence>(name, "a", "one", _ => new("renewed"), Token);
        await world.System().State.UpdateAsync<Presence>(name, "a", "one", _ => new("confirmed"), Token);
        await second.DisposeAsync();
        Assert.Equal("confirmed", Assert.Single(await author.GetAsync<Presence>(name, "a", Token)).Value.Status);
        await Eventually.TrueAsync(async () => (await author.GetAsync<Presence>(name, "a", Token)).Count == 0, TimeSpan.FromSeconds(6));
    }

    [Fact]
    public async Task Erasing_an_earlier_writer_removes_entries_tied_to_that_visit()
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true, register: Register);
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var first = await world.OpenAsync(ada, Order);
        await using var second = await world.OpenAsync(ben, Order);
        await Task.WhenAll(first.UntilAsync("ready"), second.UntilAsync("ready"));
        foreach (var name in new[] { "together", "ephemeral-together" })
        {
            await world.Call(ada).State.SetAsync(name, "a", "one", new Presence("first"), Token);
            await world.Call(ben).State.UpdateAsync<Presence>(name, "a", "one", _ => new("second"), Token);
        }

        await using var command = await Product.BuildAsync(postgres, Register, new() { Database = world.Database, Sites = world.First.Sites });
        var (code, output) = await command.RunAsync("contact", "erase", $"{ada}");
        Assert.True(code == 0, output);
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.shared_state"));
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.ephemeral_state"));
    }

    [Fact]
    public async Task Only_the_last_tab_of_a_silent_counts_only_scope_ends_the_authors_entries()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
        {
            p.Scope("desk").WithoutRecord("A desk.").Allow(Rule.SignedIn()).TrackPresence().LeaveAfter(TimeSpan.FromSeconds(2));
            p.State<Presence>("while", "desk", durable: false).EndsWithPresence();
        });
        var second = await world.AddInstanceAsync();
        object[] desk = [new { name = "desk", key = "a" }];
        var ada = Guid.NewGuid();
        var state = world.Call(ada).State;
        Assert.False(await state.TrySetAsync("while", "a", "lock", new Presence("absent"), Token));
        var one = await world.OpenAsync(ada, desk);
        var other = await world.OpenAsync(ada, desk, on: second);
        await one.UntilAsync("ready");
        await other.UntilAsync("ready");
        await Eventually.PassesAsync(async () => Assert.Equal(2L, await world.ScalarAsync("SELECT count(*) FROM portaqor.live_presence WHERE scope = 'desk'")));
        await state.AppendAsync("while", "a", new Presence("first"), 2, Token);
        Assert.True(await state.TrySetAsync("while", "a", "lock", new Presence("second"), Token));
        await one.DisposeAsync();
        await Task.Delay(2500, Token);
        Assert.Equal(2, (await state.GetAsync<Presence>("while", "a", Token)).Count);
        await other.DisposeAsync();
        await Eventually.TrueAsync(async () => (await state.GetAsync<Presence>("while", "a", Token)).Count == 0, TimeSpan.FromSeconds(6));
        await world.SweepAsync();
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.ephemeral_state WHERE name = 'while'"));
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE kind = 'presence' AND subject = 'desk'"));
    }

    [Fact]
    public async Task Unlogged_state_survives_neither_a_base_backup_nor_a_database_crash()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker is required.");
        await using var server = await PostgresServer.StartAsync("state", durable: true);
        var database = await Schema.CreateDatabaseAsync(server);
        await using var world = await EchoWorld.StartAsync(postgres, register: Register, database: database);
        var state = world.System().State;
        var (secret, control) = (Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
        await state.SetAsync("note", "a", "one", new Presence(secret), Token);
        await state.SetAsync("stored", "a", "one", new Presence(control), Token);
        Assert.True(Assert.IsType<bool>(await world.ScalarAsync("SELECT relpersistence = 'u' FROM pg_class WHERE oid = 'portaqor.ephemeral_state'::regclass")));
        await world.ExecuteAsync("ANALYZE portaqor.ephemeral_state");
        await server.RunAsync("pg_basebackup", "-U", "postgres", "-D", "/tmp/backup", "-X", "stream", "--checkpoint=fast", "--no-sync");
        var name = new NpgsqlConnectionStringBuilder(database).Database!;
        await server.RunAsync("pg_dump", "-U", "postgres", "--no-sync", "-f", "/tmp/default.sql", name);
        await server.RunAsync("pg_dump", "-U", "postgres", "--no-sync", "--no-unlogged-table-data", "-f", "/tmp/excluded.sql", name);
        Assert.Equal("/tmp/default.sql", (await FindAsync(secret)).Trim());
        var found = await FindAsync(control);
        foreach (var path in (string[])["/tmp/default.sql", "/tmp/excluded.sql", "/tmp/backup/base/", "/pg_wal/"]) Assert.Contains(path, found, StringComparison.Ordinal);

        await server.KillAsync();
        await server.StartAgainAsync();
        await Eventually.PassesAsync(async () =>
        {
            Assert.Empty(await state.GetAsync<Presence>("note", "a", Token));
            Assert.Single(await state.GetAsync<Presence>("stored", "a", Token));
        }, TimeSpan.FromSeconds(30));
        await state.AppendAsync("note", "a", new Presence("again"), 1, Token);
        Assert.Single(await state.GetAsync<Presence>("note", "a", Token));

        // BusyBox grep stops at embedded zeroes. Split binary pages there before looking for the marker.
        Task<string> FindAsync(string text) => server.RunWithEnvironmentAsync(new Dictionary<string, string> { ["MARK"] = text }, "sh", "-c", """
            for path in /tmp/default.sql /tmp/excluded.sql /tmp/backup/base/ /tmp/backup/pg_wal/ "$PGDATA/pg_wal/"
            do
                if find "$path" -type f -exec cat {} + | tr -s '\000' '\n' | grep -qF "$MARK"; then echo "$path"; fi
            done
            """);
    }
}
