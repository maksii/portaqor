using Npgsql;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>
/// The steps of <c>docs/guides/backup-and-restore.md</c> with their commands: <c>pg_dump</c> and <c>pg_restore</c> of the server, and the host as a
/// process of its own, with a role that owns the schema and a service role.
/// </summary>
public sealed class RestoreGuideTests(PostgresFixture postgres)
{
    [Fact]
    public async Task A_dump_restored_into_a_new_database_runs_nothing_until_staff_release_it()
    {
        var server = await postgres.ServerAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var (owner, service, database, restored) = ($"owner_{suffix}", $"service_{suffix}", $"live_{suffix}", $"restored_{suffix}");
        // Invented for this run.
        var password = Guid.NewGuid().ToString("N");
        foreach (var role in (string[])[owner, service]) await PsqlAsync("postgres", $"CREATE ROLE {role} LOGIN PASSWORD '{password}'");
        await server.RunAsync("createdb", "-U", "postgres", "-O", owner, database);

        string Connection(string name, string role) =>
            new NpgsqlConnectionStringBuilder(server.ConnectionString(name)) { Username = role, Password = password }.ConnectionString;

        await using var world = await HostWorld.StartAsync(postgres, server.ConnectionString(database));
        await UpgradeAsync(world, Connection(database, owner), service);

        await world.UseDatabaseAsync(Connection(database, service));
        Guid finished, waiting, contact = Guid.NewGuid();
        var jobs = new List<Guid>();
        TaskCompletionSource release;
        string stopped;
        await using (var host = await world.StartHostAsync())
        {
            finished = await world.StartJobAsync(host);
            await world.WaitForAsync(finished, "succeeded");
            waiting = await world.StartJobAsync(host, contact, "wait");
            await world.WaitForAsync(waiting, "waiting");
            release = world.Hold("begin", attempt: 1);
            for (var number = 0; number < 3; number++) jobs.Add(await world.StartJobAsync(host, contact));
            await Eventually.TrueAsync(async () => await StatesAsync(world) == "succeeded waiting running running queued");

            // Back up, while work runs.
            await server.RunAsync("pg_dump", "-U", "postgres", "--no-unlogged-table-data", "-Fc", "-f", $"/tmp/{database}.dump", database);

            // The work goes on and finishes after the backup.
            release.SetResult();
            await world.SendAnswerAsync(host, waiting, contact);
            foreach (var job in jobs.Append(waiting)) await world.WaitForAsync(job, "succeeded");
            Assert.Equal(5, world.Service.Effects);
            // 1. Stop all instances, and note the time.
            Assert.Equal(0, await host.StopAsync());
            stopped = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }

        // 2. Restore into a new, empty database. The roles are there.
        await server.RunAsync("createdb", "-U", "postgres", restored);
        await server.RunAsync("pg_restore", "-U", "postgres", "-d", restored, "--exit-on-error", $"/tmp/{database}.dump");
        await server.RunAsync("rm", $"/tmp/{database}.dump");
        // 3. Run upgrade with the role that owns the schema.
        await UpgradeAsync(world, Connection(restored, owner), service);
        await world.UseDatabaseAsync(Connection(restored, service));

        // 4. Start all instances paused.
        world.Paused = true;
        // Everything that jobs have told the service so far. It knows a repeated effect by its key, so the requests are counted, not the effects.
        var told = world.Service.Requests.Count;
        await using (var paused = await world.StartHostAsync())
        {
            const string Unfinished = "succeeded waiting running running queued";
            // Without the pause the two "running" jobs of the dump would be taken back once their leases are over, and run again. So let those
            // end first, and then let the instance say twice that it lives: it has had its rounds.
            await Eventually.TrueAsync(async () => await world.ScalarAsync(
                "SELECT bool_and(lease_until < clock_timestamp())::text FROM portaqor.job WHERE state = 'running'") == "true", TimeSpan.FromSeconds(60));
            for (var round = 0; round < 2; round++)
            {
                const string Seen = "SELECT max(seen_at)::text FROM portaqor.instance WHERE stopped_at IS NULL";
                var seen = await world.ScalarAsync(Seen);
                await Eventually.TrueAsync(async () => await world.ScalarAsync(Seen) != seen, TimeSpan.FromSeconds(60));
            }

            Assert.Equal(Unfinished, await StatesAsync(world));
            Assert.Equal(told, world.Service.Requests.Count);

            // After a restore: list, and decide for each group.
            var listed = await CommandAsync(world, "work", "list");
            Assert.Contains("main/customers  script  queued  1 jobs", listed, StringComparison.Ordinal);
            Assert.Contains("main/customers  script  running  2 jobs", listed, StringComparison.Ordinal);
            Assert.Contains("main/customers  script  waiting  1 jobs", listed, StringComparison.Ordinal);
            Assert.Contains("4 jobs of type script on main/customers: released.", await CommandAsync(world, "work", "release", "--site", "customers", "--type", "script"), StringComparison.Ordinal);

            // What was released runs, while the service is still paused. What was started after the release waits.
            var later = await world.StartJobAsync(paused, contact);
            await world.SendAnswerAsync(paused, waiting, contact);
            foreach (var job in jobs.Append(waiting)) await world.WaitForAsync(job, "succeeded", TimeSpan.FromSeconds(60));
            Assert.Equal("queued", await world.StateAsync(later));
            Assert.True(world.Service.Requests.Count > told);

            // Work that the paused service accepted is not of the backup, so a discard leaves it.
            Assert.Contains("0 jobs of type script on main/customers: discarded.",
                await CommandAsync(world, "work", "discard", "--site", "customers", "--type", "script", "--before", stopped), StringComparison.Ordinal);
            Assert.Equal("queued", await world.StateAsync(later));
        }

        // Then remove Paused and restart: every unfinished job that was not discarded runs.
        world.Paused = false;
        await using (var again = await world.StartHostAsync())
        {
            var last = await world.ScalarAsync("SELECT id::text FROM portaqor.job ORDER BY created_at DESC LIMIT 1");
            await world.WaitForAsync(Guid.Parse(last!), "succeeded", TimeSpan.FromSeconds(60));
        }
    }

    private static async Task<string?> StatesAsync(HostWorld world) => await world.ScalarAsync("SELECT string_agg(state, ' ' ORDER BY created_at) FROM portaqor.job");

    private static async Task UpgradeAsync(HostWorld world, string owner, string service)
    {
        await world.UseDatabaseAsync(owner);
        await CommandAsync(world, "upgrade", "--service-role", service);
    }

    private static async Task<string> CommandAsync(HostWorld world, params string[] arguments)
    {
        await using var command = await world.StartHostAsync(arguments: arguments);
        var code = await command.WaitForExitAsync();
        var output = string.Join('\n', command.Output);
        Assert.True(code == 0, output);
        return output;
    }

    private async Task PsqlAsync(string database, string sql) =>
        await (await postgres.ServerAsync()).RunAsync("psql", "-U", "postgres", "-d", database, "-v", "ON_ERROR_STOP=1", "-c", sql);
}
