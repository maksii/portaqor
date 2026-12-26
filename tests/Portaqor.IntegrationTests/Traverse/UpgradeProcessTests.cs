using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>The command <c>upgrade</c> as a process of its own, which dies in the middle of its work.</summary>
public sealed class UpgradeProcessTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// Somebody who reads the table of inputs holds the upgrade up: the change of the table waits for its lock, and the index for the end of the
    /// transaction. The process is killed while it waits, and a new one finishes the work, also when PostgreSQL ended the waiting statement.
    /// </summary>
    [Theory]
    [InlineData(1, "ADD COLUMN id uuid", false)]
    [InlineData(2, "CREATE UNIQUE INDEX CONCURRENTLY", false)]
    [InlineData(2, "CREATE UNIQUE INDEX CONCURRENTLY", true)]
    public async Task An_upgrade_that_is_killed_in_the_middle_can_be_repeated(int applied, string statement, bool serverEndsItToo)
    {
        var connection = await postgres.CreateDatabaseAsync();
        using var test = new TestDatabase(connection);
        await new Migrator(test.Database, TimeProvider.System).RunAsync([.. Migration.All.Take(applied)], null, _ => { }, Token);
        await using var world = await HostWorld.StartAsync(postgres, connection);
        await using var reader = await test.Database.OpenAsync(Token);
        await using var reading = await reader.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, Token);
        await using (var read = new NpgsqlCommand("SELECT count(*) FROM portaqor.job_input", reader)) await read.ExecuteScalarAsync(Token);

        await using var first = await world.StartHostAsync(arguments: "upgrade");
        var waiting = $"""
            SELECT pid::text FROM pg_stat_activity
             WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%{statement}%' AND pid <> pg_backend_pid()
            """;
        await Eventually.TrueAsync(async () => await test.ScalarAsync(waiting) is string, what: "the upgrade that waits");
        var backend = (string)(await test.ScalarAsync(waiting))!;
        await first.KillAsync();
        if (serverEndsItToo) await test.ScalarAsync($"SELECT pg_terminate_backend({backend})");
        await reading.CommitAsync(Token);
        Assert.Equal(applied, await test.ScalarAsync("SELECT max(version) FROM portaqor.schema_version"));

        await using var second = await world.StartHostAsync(arguments: "upgrade");
        var code = await second.WaitForExitAsync();
        Assert.True(code == 0, string.Join('\n', second.Output));

        Assert.Equal(Migration.Newest, await test.ScalarAsync("SELECT max(version) FROM portaqor.schema_version"));
        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM pg_index WHERE NOT indisvalid"));
        Assert.Equal(true, await test.ScalarAsync("SELECT indisunique AND indisvalid FROM pg_index WHERE indexrelid = 'portaqor.job_input_id'::regclass"));
        // And a service of this version starts on it.
        await using var host = await world.StartHostAsync();
    }
}

/// <summary>
/// The host of one version and the same program one version later, whose job has a new version with another input, on a schema that was changed
/// while the old one ran. The jobs are those of the old one: two that run, one that waits for a slot and one that waits for an answer.
/// </summary>
public sealed class NextVersionTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Queued_running_and_waiting_jobs_go_on_in_the_next_version_with_a_changed_schema()
    {
        await using var world = await HostWorld.StartAsync(postgres);
        using var test = new TestDatabase(world.ConnectionString);
        await using var old = await world.StartHostAsync();
        var contact = Guid.NewGuid();
        var waiting = await world.StartJobAsync(old, contact, "wait");
        await world.WaitForAsync(waiting, "waiting");
        var release = world.Hold("begin", attempt: 1);
        // A contact has two running jobs at most, so the third one stays queued.
        var jobs = new List<Guid>();
        for (var number = 0; number < 3; number++) jobs.Add(await world.StartJobAsync(old, contact));
        await Eventually.TrueAsync(async () => await world.ScalarAsync("SELECT string_agg(state, ' ' ORDER BY created_at) FROM portaqor.job") == "waiting running running queued");

        // What "upgrade" of the next version does: its files after those that the database has, while the old version runs.
        (string, string)[] files =
        [
            .. Migration.All.Select(migration => (migration.Name, migration.Text)),
            ($"{Migration.Newest + 1:0000}_next_version.sql", "ALTER TABLE portaqor.job ADD COLUMN next_version text;"),
        ];
        await new Migrator(test.Database, TimeProvider.System).RunAsync(Migration.Read(files), null, _ => { }, Token);

        await using var next = await world.StartHostAsync(build: "JobHostNext");
        Assert.Equal(0, await old.StopAsync());
        release.SetResult();
        await world.SendAnswerAsync(next, waiting, contact);
        foreach (var job in jobs.Append(waiting)) await world.WaitForAsync(job, "succeeded");

        // Each ran to its end in the next version, which converted the input that the old one had stored.
        Assert.Equal(4L, await test.ScalarAsync("SELECT count(*) FROM portaqor.job WHERE state = 'succeeded' AND job_version = 1 AND result->>'text' LIKE 'version 2: converted %'"));
        // The two that ran were given back and went on; the queued one started there. None counts as failed, and no effect happened twice.
        Assert.Equal("0", await world.ScalarAsync("SELECT max(failures)::text FROM portaqor.job"));
        Assert.Equal(4, world.Service.Effects);
    }
}
