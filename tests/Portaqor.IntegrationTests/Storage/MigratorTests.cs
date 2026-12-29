using System.Diagnostics;
using Npgsql;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Storage;

public sealed class MigratorTests(PostgresFixture postgres)
{
    private readonly List<string> _lines = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Several_upgrades_at_once_apply_each_file_once()
    {
        using var test = new TestDatabase(await postgres.CreateDatabaseAsync());

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RunAsync(test, Migration.All)));
        await RunAsync(test, Migration.All);

        Assert.Equal((long)Migration.All.Count, await test.ScalarAsync("SELECT count(*) FROM portaqor.schema_version"));
        Assert.Equal(Migration.All.Count, _lines.Count(line => line.EndsWith(" is applied.", StringComparison.Ordinal)));
        Assert.Equal(1L, await test.ScalarAsync("SELECT count(*) FROM portaqor.deployment"));
    }

    [Fact]
    public async Task A_file_that_was_changed_after_it_was_applied_stops_the_upgrade()
    {
        using var test = await CreateAsync();
        var changed = Files(("0001_initial.sql", "-- changed"), ("0002_more.sql", "CREATE TABLE portaqor.more (id int)"));

        var exception = await Assert.ThrowsAsync<PortaqorException>(() => RunAsync(test, changed));

        Assert.StartsWith("0001_initial.sql is not the file", exception.Message, StringComparison.Ordinal);
        Assert.Null(await test.ScalarAsync("SELECT to_regclass('portaqor.more')::text"));
    }

    [Fact]
    public async Task Inputs_from_schema_0001_survive_the_addition_of_input_ids()
    {
        using var test = new TestDatabase(await postgres.CreateDatabaseAsync());
        await RunAsync(test, [Migration.All[0]]);
        var job = Guid.CreateVersion7();
        await test.ExecuteAsync($"""
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, max_failures, reference, state, wait_name, wait_deadline)
            VALUES ('{job}', 'main', 'site', 'work', 1, 'application', 'erp', 3, 'ABCD-EFGH', 'waiting', 'approval', now() + interval '1 day')
            """);
        // The insert for schema 0001 omits the ID column.
        var old = $"INSERT INTO portaqor.job_input (job_id, name, value, originator_kind, originator_name) VALUES ('{job}', 'approval', '1', 'application', 'erp')";
        await test.ExecuteAsync(old);

        await RunAsync(test, Migration.All);
        await test.ExecuteAsync(old);

        // The existing input keeps its null ID. The same insert now gets an ID by default.
        Assert.Equal("2/1", await test.ScalarAsync("SELECT count(*) || '/' || count(id) FROM portaqor.job_input"));
        // The new service stores an input once, also when its commit is sent again.
        var again = $"""
            INSERT INTO portaqor.job_input (job_id, name, value, originator_kind, originator_name, id)
            VALUES ('{job}', 'approval', '2', 'application', 'erp', '{Guid.CreateVersion7()}') ON CONFLICT (id) DO NOTHING
            """;
        await test.ExecuteAsync(again);
        await test.ExecuteAsync(again);
        Assert.Equal(3L, await test.ScalarAsync("SELECT count(*) FROM portaqor.job_input"));
        Assert.Equal(true, await test.ScalarAsync("SELECT indisvalid FROM pg_index WHERE indexrelid = 'portaqor.audit_entry_job'::regclass"));
        Assert.Equal(true, await test.ScalarAsync("SELECT resubmitted_as IS NULL AND resubmitted_from IS NULL FROM portaqor.job"));
        Assert.Equal(1, await test.ScalarAsync("SELECT compatible_from FROM portaqor.schema_version ORDER BY version DESC LIMIT 1"));
    }

    [Fact]
    public async Task A_job_from_1_0_0_can_be_retried_after_the_audit_and_resubmission_upgrades()
    {
        using var test = new TestDatabase(await postgres.CreateDatabaseAsync());
        // v1.0.0 shipped migrations 0001 through 0003. MigrationTests pins their checksums.
        await RunAsync(test, [.. Migration.All.Take(3)]);
        Assert.Equal(3, await test.ScalarAsync("SELECT max(version) FROM portaqor.schema_version"));
        var job = Guid.CreateVersion7();
        var audit = Guid.CreateVersion7();
        await test.ExecuteAsync($"""
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, reference, state, finished_at)
            VALUES ('{job}', 'main', 'site', 'work', 1, 'system', 'erp', 'ABCD-EFGH', 'failed', now());
            INSERT INTO portaqor.audit_entry (id, environment, site, originator_kind, originator_name, operation, reference, job_id, due_at)
            VALUES ('{audit}', 'main', 'site', 'system', 'erp', 'work', 'ABCD-EFGH', '{job}', now())
            """);

        await RunAsync(test, Migration.All);

        Assert.Equal((long)Migration.Newest - 3, await test.ScalarAsync("SELECT count(*) FROM portaqor.schema_version WHERE version > 3 AND compatible_from <= 3"));
        Assert.Equal(true, await test.ScalarAsync("SELECT relpersistence = 'u' FROM pg_class WHERE oid = 'portaqor.live_presence'::regclass"));
        Assert.Equal(true, await test.ScalarAsync("SELECT indisvalid FROM pg_index WHERE indexrelid = 'portaqor.live_presence_expiry'::regclass"));
        Assert.Equal(true, await test.ScalarAsync("SELECT indisvalid FROM pg_index WHERE indexrelid = 'portaqor.notification_expiry'::regclass"));
        Assert.Equal(true, await test.ScalarAsync("SELECT indisvalid FROM pg_index WHERE indexrelid = 'portaqor.notification_lookup'::regclass"));
        Assert.Equal(true, await test.ScalarAsync("SELECT indisvalid FROM pg_index WHERE indexrelid = 'portaqor.notification_receipt_contact'::regclass"));
        Assert.Equal(true, await test.ScalarAsync("SELECT indisvalid FROM pg_index WHERE indexrelid = 'portaqor.notification_by_recipient'::regclass"));
        Assert.Equal(true, await test.ScalarAsync("SELECT indisvalid FROM pg_index WHERE indexrelid = 'portaqor.audit_entry_job'::regclass"));
        Assert.Equal(audit, await test.ScalarAsync($"SELECT id FROM portaqor.audit_entry WHERE job_id = '{job}'"));
        Assert.Equal(true, await test.ScalarAsync($"SELECT resubmitted_as IS NULL AND resubmitted_from IS NULL FROM portaqor.job WHERE id = '{job}'"));

        // The retry statement is shared with v1.0.0. The new constraint must still allow a retry of an existing job.
        Assert.Equal(job, await test.ScalarAsync(JobSql.Retry, new NpgsqlParameter<Guid> { TypedValue = job }, new NpgsqlParameter<string> { TypedValue = "staff" }));
        Assert.Equal("queued", await test.ScalarAsync($"SELECT state FROM portaqor.job WHERE id = '{job}'"));
        var failure = await Assert.ThrowsAsync<PostgresException>(() => test.ExecuteAsync($"UPDATE portaqor.job SET resubmitted_as = gen_random_uuid() WHERE id = '{job}'"));
        Assert.Equal("job_resubmitted_finished", failure.ConstraintName);
    }

    [Fact]
    public async Task Jobs_state_and_receipts_from_1_1_1_survive_upgrade_and_accept_old_host_writes()
    {
        using var test = new TestDatabase(await postgres.CreateDatabaseAsync());
        await RunAsync(test, [.. Migration.All.Take(12)]);
        Assert.Equal(12, await test.ScalarAsync("SELECT max(version) FROM portaqor.schema_version"));

        Task WriteAsync(Guid job) => test.ExecuteAsync($$"""
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, reference, state)
            VALUES ('{{job}}', 'main', 'site', 'work', 1, 'system', 'erp', 'ABCD-EFGH', 'queued');
            INSERT INTO portaqor.shared_state (environment, site, name, scope_key, entry_key, owner, value, expires_at)
            VALUES ('main', 'site', 'draft', 'a', '{{job}}', 'system:erp', '{"number":17}', now() + interval '1 hour');
            INSERT INTO portaqor.request_key (key_hash, environment, site, operation, content_hash, owner, state, deadline_at, status, result, job_id, reference)
            VALUES (sha256(uuid_send('{{job}}')), 'main', 'site', 'start', sha256('input'), gen_random_uuid(), 'done',
                    now(), 200, '{"accepted":true}', '{{job}}', 'ABCD-EFGH')
            """);

        var existing = Guid.CreateVersion7();
        var duringRollout = Guid.CreateVersion7();
        await WriteAsync(existing);
        await RunAsync(test, Migration.All);
        await WriteAsync(duringRollout);
        await RunAsync(test, Migration.All);
        foreach (var job in new[] { existing, duringRollout })
        {
            Assert.True(await test.ScalarAsync($"""
                SELECT j.state = 'queued' AND NOT j.lock_checked AND s.value ->> 'number' = '17'
                       AND s.audience IS NULL AND s.viewers IS NULL AND r.result_until IS NULL
                       AND r.state = 'done' AND r.result ->> 'accepted' = 'true' AND r.content_hash = sha256('input')
                  FROM portaqor.job j JOIN portaqor.request_key r ON r.job_id = j.id
                  JOIN portaqor.shared_state s ON s.entry_key = j.id::text
                 WHERE j.id = '{job}' AND r.key_hash = sha256(uuid_send(j.id))
                """) is true);
        }
    }

    [Fact]
    public async Task A_file_that_fails_leaves_nothing()
    {
        using var test = await CreateAsync();

        var exception = await Assert.ThrowsAsync<PortaqorException>(() => RunAsync(test, WithNext("CREATE TABLE portaqor.more (id int); SELECT nonsense")));

        Assert.StartsWith($"{Migration.Newest + 1:0000}_next.sql failed. PostgreSQL answered 42703: ", exception.Message, StringComparison.Ordinal);
        Assert.Null(await test.ScalarAsync("SELECT to_regclass('portaqor.more')::text"));
        Assert.Equal(Migration.Newest, await test.ScalarAsync("SELECT max(version) FROM portaqor.schema_version"));
    }

    [Fact]
    public async Task A_long_reader_does_not_stop_everybody_behind_the_upgrade()
    {
        using var test = await CreateAsync();
        await using var reader = await test.Database.OpenAsync(Token);
        await using var reading = await reader.BeginTransactionAsync(Token);
        await using (var read = new NpgsqlCommand("SELECT count(*) FROM portaqor.counter", reader)) await read.ExecuteScalarAsync(Token);

        var next = Migration.Newest + 1;
        var upgrade = RunAsync(test, WithNext($"-- portaqor: compatible from {next}\nALTER TABLE portaqor.counter ADD COLUMN more int"));
        var longest = TimeSpan.Zero;
        for (var start = Stopwatch.GetTimestamp(); Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(4);)
        {
            var before = Stopwatch.GetTimestamp();
            await test.ScalarAsync("SELECT count(*) FROM portaqor.counter");
            longest = TimeSpan.FromTicks(Math.Max(longest.Ticks, Stopwatch.GetElapsedTime(before).Ticks));
            await Task.Delay(20, Token);
        }

        Assert.False(upgrade.IsCompleted);
        // Others did wait behind the ALTER TABLE, but only for its limit of one second. Without a limit they would wait for the reader.
        Assert.InRange(longest.TotalMilliseconds, 300, 3000);

        await reading.CommitAsync(Token);
        await upgrade;
        Assert.Equal($"{next}/{next}", await test.ScalarAsync("SELECT version || '/' || compatible_from FROM portaqor.schema_version ORDER BY version DESC LIMIT 1"));
    }

    [Fact]
    public async Task A_valid_index_left_before_recording_the_migration_is_accepted()
    {
        using var test = await CreateAsync();
        await test.ExecuteAsync("DELETE FROM portaqor.schema_version WHERE version IN (3, 4)");

        await RunAsync(test, Migration.All);

        Assert.Equal((long)Migration.All.Count, await test.ScalarAsync("SELECT count(*) FROM portaqor.schema_version"));
    }

    [Theory]
    [InlineData("CREATE INDEX refusal_calls ON portaqor.counter (hits)")]
    [InlineData("CREATE INDEX refusal_calls ON portaqor.refusal_count (reason)")]
    [InlineData("CREATE INDEX refusal_calls ON portaqor.refusal_count (calls) WHERE calls > 0")]
    [InlineData("CREATE UNIQUE INDEX refusal_calls ON portaqor.refusal_count (calls)")]
    public async Task A_different_index_with_the_same_name_does_not_count_as_an_upgrade(string statement)
    {
        using var test = await CreateAsync();
        await test.ExecuteAsync(statement);
        var next = WithNext("-- portaqor: no transaction\nCREATE INDEX CONCURRENTLY IF NOT EXISTS refusal_calls ON portaqor.refusal_count (calls)");

        var failure = await Assert.ThrowsAsync<PortaqorException>(() => RunAsync(test, next));

        Assert.Contains("refusal_calls", failure.Message, StringComparison.Ordinal);
        Assert.Equal(Migration.Newest, await test.ScalarAsync("SELECT max(version) FROM portaqor.schema_version"));
    }

    [Fact]
    public async Task A_btree_on_the_same_fields_cannot_replace_the_conversation_invitation_index()
    {
        using var test = await CreateAsync();
        await test.ExecuteAsync("CREATE INDEX test_conversations ON portaqor.conversation (audience)");
        var next = WithNext("-- portaqor: no transaction\nCREATE INDEX CONCURRENTLY IF NOT EXISTS test_conversations ON portaqor.conversation USING gin(audience)");

        var failure = await Assert.ThrowsAsync<PortaqorException>(() => RunAsync(test, next));
        Assert.Contains("test_conversations", failure.Message, StringComparison.Ordinal);
        Assert.Equal(Migration.Newest, await test.ScalarAsync("SELECT max(version) FROM portaqor.schema_version"));
    }

    [Fact]
    public async Task An_upgrade_does_not_remove_an_unrelated_index_being_built()
    {
        using var test = await CreateAsync();
        await test.ExecuteAsync("INSERT INTO portaqor.refusal_count SELECT now(), 'main', 'site', 'r' || i, 1 FROM generate_series(1, 2) i");
        await Assert.ThrowsAsync<PostgresException>(() => test.ExecuteAsync("CREATE UNIQUE INDEX CONCURRENTLY other_calls ON portaqor.refusal_count (calls)"));

        await RunAsync(test, WithNext("-- portaqor: no transaction\nCREATE INDEX CONCURRENTLY IF NOT EXISTS refusal_calls ON portaqor.refusal_count (calls)"));

        Assert.Equal(false, await test.ScalarAsync("SELECT indisvalid FROM pg_index WHERE indexrelid = to_regclass('portaqor.other_calls')"));
        Assert.Equal(true, await test.ScalarAsync("SELECT indisvalid FROM pg_index WHERE indexrelid = to_regclass('portaqor.refusal_calls')"));
    }

    [Fact]
    public async Task An_interrupted_index_is_built_again()
    {
        using var test = await CreateAsync();
        await test.ExecuteAsync("INSERT INTO portaqor.refusal_count SELECT now(), 'main', 'site', 'r' || i, 1 FROM generate_series(1, 2) i");
        // It fails because of the two equal values, and leaves an index that is not valid.
        await Assert.ThrowsAsync<PostgresException>(() => test.ExecuteAsync("CREATE UNIQUE INDEX CONCURRENTLY refusal_calls ON portaqor.refusal_count (calls)"));
        Assert.Equal(false, await IsValidAsync());

        await RunAsync(test, WithNext("-- portaqor: no transaction\nCREATE INDEX CONCURRENTLY IF NOT EXISTS refusal_calls ON portaqor.refusal_count (calls)"));

        Assert.Equal(true, await IsValidAsync());
        Assert.Equal(Migration.Newest + 1, await test.ScalarAsync("SELECT max(version) FROM portaqor.schema_version"));

        Task<object?> IsValidAsync() => test.ScalarAsync("SELECT indisvalid FROM pg_index WHERE indexrelid = to_regclass('portaqor.refusal_calls')");
    }

    [Theory]
    [InlineData(6, "live_presence_expiry")]
    [InlineData(8, "notification_expiry")]
    public async Task A_released_host_can_restart_if_the_index_after_a_new_table_fails(int version, string index)
    {
        using var owner = new TestDatabase(await postgres.CreateDatabaseAsync());
        var role = await CreateRoleAsync(owner, "-Service");
        await RunAsync(owner, [.. Migration.All.Take(3)], role);
        // A conflicting index stops the upgrade before its final grants.
        await owner.ExecuteAsync($"CREATE INDEX {index} ON portaqor.counter (hits)");
        var failure = await Assert.ThrowsAsync<PortaqorException>(() => RunAsync(owner, Migration.All, role));
        Assert.Contains(index, failure.Message, StringComparison.Ordinal);
        Assert.Equal(version, await owner.ScalarAsync("SELECT max(version) FROM portaqor.schema_version"));

        // The 1.0.0 startup check includes every table, even the ones it never uses.
        using var service = SignInAs(owner, role);
        await using var connection = await service.Database.OpenAsync(Token);
        Assert.Empty(await ServiceRole.FindMissingAsync(connection, Token));
    }

    [Fact]
    public async Task The_role_of_the_service_can_work_but_not_change_the_schema()
    {
        using var owner = new TestDatabase(await postgres.CreateDatabaseAsync());
        var role = await CreateRoleAsync(owner);

        await RunAsync(owner, Migration.All, role);
        // A second time finds nothing to give.
        await RunAsync(owner, Migration.All, role);

        using var service = SignInAs(owner, role);
        await using var connection = await service.Database.OpenAsync(Token);
        Assert.Empty(await ServiceRole.FindMissingAsync(connection, Token));
        await service.ExecuteAsync("INSERT INTO portaqor.refusal_count VALUES (now(), 'main', 'site', 'reason', 1)");
        await service.ExecuteAsync("TRUNCATE portaqor.temporary_file_piece_007");
        await service.ExecuteAsync("DELETE FROM portaqor.log_entry");
        foreach (var forbidden in new[]
        {
            "CREATE TABLE portaqor.mine (id int)", "ALTER TABLE portaqor.job ADD COLUMN mine int", "DROP TABLE portaqor.job", "TRUNCATE portaqor.job",
            "UPDATE portaqor.schema_version SET compatible_from = 1", "DELETE FROM portaqor.schema_version",
        })
        {
            var exception = await Assert.ThrowsAsync<PostgresException>(() => service.ExecuteAsync(forbidden));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, exception.SqlState);
        }

        Assert.Equal("30s 5s 15s off", await service.ScalarAsync("""
            SELECT concat_ws(' ', current_setting('statement_timeout'), current_setting('lock_timeout'),
                             current_setting('idle_in_transaction_session_timeout'), current_setting('jit'))
            """));
    }

    [Fact]
    public async Task An_owner_that_may_not_change_the_role_gets_the_settings_to_pass_on()
    {
        using var admin = new TestDatabase(await postgres.CreateDatabaseAsync());
        var (ownerRole, serviceRole) = (await CreateRoleAsync(admin), await CreateRoleAsync(admin, "-Service"));
        var name = new NpgsqlConnectionStringBuilder(admin.Settings.Database.Connection.Value).Database;
        await admin.ExecuteAsync($"GRANT CREATE ON DATABASE {name} TO {ownerRole}");
        using var owner = SignInAs(admin, ownerRole);

        await RunAsync(owner, Migration.All, serviceRole);

        Assert.Contains(_lines, line => line.Contains("could NOT be set", StringComparison.Ordinal));
        foreach (var setting in new[] { "statement_timeout = '30s'", "lock_timeout = '5s'", "idle_in_transaction_session_timeout = '15s'", "jit = off" })
            Assert.Contains($"  ALTER ROLE \"{serviceRole}\" IN DATABASE {name} SET {setting};", _lines);
        using var service = SignInAs(admin, serviceRole);
        await using var connection = await service.Database.OpenAsync(Token);
        Assert.Empty(await ServiceRole.FindMissingAsync(connection, Token));

        // What is printed can be run as it is.
        foreach (var line in _lines.Where(line => line.StartsWith("  ALTER", StringComparison.Ordinal))) await admin.ExecuteAsync(line);
    }

    [Fact]
    public async Task A_role_that_does_not_exist_is_named()
    {
        using var test = new TestDatabase(await postgres.CreateDatabaseAsync());

        var exception = await Assert.ThrowsAsync<PortaqorException>(() => RunAsync(test, Migration.All, "nobody'; DROP SCHEMA portaqor; --"));

        Assert.Contains("does not exist", exception.Message, StringComparison.Ordinal);
        Assert.Equal((long)Migration.Newest, await test.ScalarAsync("SELECT count(*) FROM portaqor.schema_version"));
    }

    private static IReadOnlyList<Migration> Files(params (string, string)[] files) => Migration.Read(files);

    /// <summary>The real files and another one after them.</summary>
    private static IReadOnlyList<Migration> WithNext(string text) =>
        Files([.. Migration.All.Select(migration => (migration.Name, migration.Text)), ($"{Migration.Newest + 1:0000}_next.sql", text)]);

    private static async Task<string> CreateRoleAsync(TestDatabase admin, string suffix = "")
    {
        var role = $"role_{Guid.NewGuid():N}{suffix}";
        await admin.ExecuteAsync($"CREATE ROLE \"{role}\" LOGIN PASSWORD 'test-password'");
        return role;
    }

    private static TestDatabase SignInAs(TestDatabase admin, string role) => new(
        new NpgsqlConnectionStringBuilder(admin.Settings.Database.Connection.Value) { Username = role, Password = "test-password" }.ConnectionString);

    private async Task<TestDatabase> CreateAsync() => new(await Schema.CreateDatabaseAsync(postgres));

    private Task RunAsync(TestDatabase test, IReadOnlyList<Migration> migrations, string? role = null) => new Migrator(test.Database, TimeProvider.System).RunAsync(
        migrations,
        role,
        line =>
        {
            lock (_lines) _lines.Add(line);
        },
        Token);
}
