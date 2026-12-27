using System.Collections.Concurrent;
using Npgsql;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>PostgreSQL itself stops, crashes or drops connections.</summary>
public sealed class ServerTests(PostgresFixture postgres)
{
    [Fact]
    public async Task No_accepted_job_is_missing_after_a_restart_and_a_crash_of_the_server()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run, so there is no PostgreSQL.");
        await using var server = await PostgresServer.StartAsync("traverse", durable: true);
        await using var lab = await JobLab.CreateAsync(server, p => p.Job<Note, Answer>("steps").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (c, input, cancellationToken) =>
        {
            for (var number = 0; number < 3; number++)
            {
                await c.StepAsync($"{number}", async (_, token) =>
                {
                    await Task.Delay(20, token);
                    return number;
                }, cancellationToken);
            }

            return new Answer(input.Text);
        }));
        var first = await lab.StartAsync(new JobInstanceOptions { Workers = 8 });
        await lab.StartAsync(new JobInstanceOptions { Workers = 8 });
        var accepted = new ConcurrentBag<Guid>();
        using var end = new CancellationTokenSource();
        var pages = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!end.IsCancellationRequested)
            {
                try
                {
                    accepted.Add(await first.StartJobAsync("steps", new Note("x"), Guid.NewGuid()));
                }
                catch (Exception exception) when (exception is CommitUnknownException or PortaqorException { Code: ErrorCode.Unavailable })
                {
                    // Not accepted, or nobody knows. The page would try again with its key.
                    await Task.Delay(100, JobLab.Token);
                }

                await Task.Delay(10, JobLab.Token);
            }
        }, JobLab.Token)).ToList();

        await Task.Delay(1000, JobLab.Token);
        await server.StopAsync();
        await server.StartAgainAsync();
        await Eventually.PassesAsync(async () => Assert.True(await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at > now() - interval '1 second'") > 0));
        await server.KillAsync();
        await server.StartAgainAsync();
        await Task.Delay(1000, JobLab.Token);
        await end.CancelAsync();
        await Task.WhenAll(pages);

        await Eventually.PassesAsync(async () =>
        {
            await lab.ExecuteAsync("UPDATE portaqor.job SET run_after = now() - interval '5 seconds' WHERE state = 'queued'");
            Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at IS NULL"));
        }, TimeSpan.FromSeconds(40));
        Assert.NotEmpty(accepted);
        Assert.Equal(accepted.Count, (int)await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE id = ANY ($1) AND state = 'succeeded'", accepted.ToArray()));
        // Every step of every job was stored once, whatever happened between.
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job j WHERE (SELECT count(*) FROM portaqor.job_step s WHERE s.job_id = j.id) <> 3"));
        // An outage is no failure of a job. Only a claim that the crash has lost may look like a lost worker.
        Assert.InRange(await lab.ScalarAsync<int>("SELECT max(failures) FROM portaqor.job"), 0, 1);
    }

    [Fact]
    public async Task A_lost_notification_connection_delays_jobs_by_the_polling_time_only()
    {
        await using var product = await Product.StartAsync(postgres, p =>
        {
            JobCaller.Register(p, "test", "customers");
            p.Job<Note, Answer>("quick").WithoutRecord("test").Allow(Rule.Systems()).Handle((_, _, _) => Task.FromResult(new Answer("")));
        }, new() { Settings = JobCaller.Settings("test") });
        await using var database = NpgsqlDataSource.Create(product.Database);
        const string Listeners = "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND query ILIKE 'LISTEN%'";
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await ScalarAsync(Listeners)));
        // Again and again, so that the jobs below cannot use it.
        using var end = new CancellationTokenSource();
        var cutting = Task.Run(async () =>
        {
            while (!end.IsCancellationRequested)
            {
                await ScalarAsync(Listeners.Replace("count(*)", "count(pg_terminate_backend(pid))", StringComparison.Ordinal));
                await Task.Delay(20, JobLab.Token);
            }
        }, JobLab.Token);
        for (var number = 0; number < 3; number++)
        {
            await ScalarAsync("""
                INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, reference, input)
                VALUES (gen_random_uuid(), 'main', 'customers', 'quick', 1, 'system', 'test', 'X', '{"text": ""}')
                """);
            await Eventually.PassesAsync(async () => Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM portaqor.job WHERE finished_at IS NULL")), TimeSpan.FromSeconds(3));
        }

        Assert.Equal(3L, await ScalarAsync("SELECT count(*) FROM portaqor.job WHERE state = 'succeeded'"));
        Assert.InRange((double)(await ScalarAsync("SELECT max(extract(epoch FROM started_at - created_at))::float8 FROM portaqor.job"))!, 0, 1.5);
        await end.CancelAsync();
        await cutting;
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await ScalarAsync(Listeners)), TimeSpan.FromSeconds(20));

        async Task<object?> ScalarAsync(string sql)
        {
            await using var command = database.CreateCommand(sql);
            return await command.ExecuteScalarAsync(JobLab.Token);
        }
    }
}
