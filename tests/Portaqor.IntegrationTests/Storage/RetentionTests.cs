using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Storage;

public sealed class RetentionTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Logs_refusal_counts_and_schedule_history_can_expire_independently()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres),
            ("Portaqor:Retention:Logs", "1.00:00:00"), ("Portaqor:Retention:RefusalCounts", "2.00:00:00"), ("Portaqor:Retention:ScheduleRuns", "3.00:00:00"));
        await CheckAsync(test, Table("log_entry"), TimeSpan.FromDays(1));
        await CheckAsync(test, Table("refusal_count"), TimeSpan.FromDays(2));
        await CheckAsync(test, Table("schedule_run"), TimeSpan.FromDays(3));
    }

    [Fact]
    public async Task Each_table_keeps_what_is_just_inside_its_time()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        var defaults = new Dictionary<string, TimeSpan>
        {
            ["job"] = TimeSpan.FromDays(30), ["request_key"] = TimeSpan.FromHours(24), ["incoming_event"] = TimeSpan.FromDays(30),
            ["webhook_delivery"] = TimeSpan.FromDays(30), ["request_problem"] = TimeSpan.FromDays(30), ["log_entry"] = TimeSpan.FromDays(30),
            ["refusal_count"] = TimeSpan.FromDays(30), ["schedule_run"] = TimeSpan.FromDays(30), ["audit_entry"] = TimeSpan.FromDays(180),
            ["counter"] = TimeSpan.Zero, ["log_switch"] = TimeSpan.Zero, ["staff_session"] = TimeSpan.Zero, ["instance"] = TimeSpan.FromDays(1),
            ["live_presence"] = TimeSpan.FromMinutes(1), ["live_presence_detail"] = TimeSpan.FromMinutes(1), ["exclusive_lock"] = TimeSpan.FromMinutes(1),
        };
        Assert.Equal(defaults.Keys.Order(), TableRetention.Tables.Select(table => table.Name).Order());

        foreach (var table in TableRetention.Tables)
        {
            await CheckAsync(test, table, defaults[table.Name]);
            if (table.Name == "job") Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.job_step"));
        }
    }

    [Fact]
    public async Task A_changed_setting_works()
    {
        using var test = new TestDatabase(
            await Schema.CreateDatabaseAsync(postgres), ("Portaqor:Retention:Audit", "1.00:00:00"), ("Portaqor:Retention:Jobs", "2.00:00:00"), ("Portaqor:Retention:Problems", "3.00:00:00"));

        await CheckAsync(test, Table("audit_entry"), TimeSpan.FromDays(1));
        await CheckAsync(test, Table("job"), TimeSpan.FromDays(2));
        await CheckAsync(test, Table("log_entry"), TimeSpan.FromDays(3));
    }

    [Fact]
    public async Task Unfinished_work_and_open_instances_stay()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        await SampleRows.InsertAsync(test, "main", Guid.NewGuid(), "x");
        await test.ExecuteAsync("UPDATE portaqor.job SET created_at = now() - interval '1 year', state = 'queued', finished_at = NULL");

        Assert.False(await Task(test, "job").RunBatchAsync(Token));

        Assert.Equal(4L, await test.ScalarAsync("SELECT count(*) FROM portaqor.job"));
    }

    [Fact]
    public async Task A_short_retention_period_does_not_remove_an_active_claim_or_a_pending_audit()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres), ("Portaqor:Retention:RequestKeys", "00:00:01"), ("Portaqor:Retention:Audit", "00:00:01"));
        await SampleRows.InsertAsync(test, "main", Guid.NewGuid(), "x");
        await test.ExecuteAsync("""
            UPDATE portaqor.request_key SET created_at = now() - interval '1 minute', state = 'started', deadline_at = now() + interval '1 minute';
            UPDATE portaqor.audit_entry SET intended_at = now() - interval '1 minute', due_at = now() + interval '1 minute'
            """);

        await Task(test, "request_key").RunBatchAsync(Token);
        await Task(test, "audit_entry").RunBatchAsync(Token);
        Assert.Equal(1L, await test.ScalarAsync("SELECT count(*) FROM portaqor.request_key"));
        Assert.Equal(2L, await test.ScalarAsync("SELECT count(*) FROM portaqor.audit_entry"));

        await test.ExecuteAsync("""
            UPDATE portaqor.request_key SET deadline_at = now() - interval '1 second';
            UPDATE portaqor.audit_entry SET due_at = now() - interval '1 second'
            """);
        await Task(test, "request_key").RunBatchAsync(Token);
        await Task(test, "audit_entry").RunBatchAsync(Token);
        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.request_key"));
        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.audit_entry"));
    }

    [Fact]
    public async Task A_delivery_that_is_still_being_tried_stays_however_old_it_is()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres), ("Portaqor:Retention:Deliveries", "00:05:00"));
        await SampleRows.InsertAsync(test, "main", Guid.NewGuid(), "x");
        await test.ExecuteAsync("UPDATE portaqor.webhook_delivery SET created_at = now() - interval '1 day'");
        await test.ExecuteAsync("UPDATE portaqor.job SET state = 'queued', finished_at = NULL WHERE id IN (SELECT job_id FROM portaqor.webhook_delivery)");

        // The next try is hours away: without the row it could not be sent.
        await Task(test, "webhook_delivery").RunBatchAsync(Token);
        Assert.Equal(1L, await test.ScalarAsync("SELECT count(*) FROM portaqor.webhook_delivery"));

        await test.ExecuteAsync("UPDATE portaqor.job SET state = 'failed', finished_at = now() WHERE id IN (SELECT job_id FROM portaqor.webhook_delivery)");
        await Task(test, "webhook_delivery").RunBatchAsync(Token);
        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.webhook_delivery"));
    }

    /// <summary>Every batch asks about a thousand deliveries. It must not read the history of all jobs for that.</summary>
    [Fact]
    public async Task Retention_of_deliveries_looks_up_their_jobs_and_does_not_read_all_of_them()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        await test.ExecuteAsync(
            """
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, state, finished_at, reference, input)
            SELECT gen_random_uuid(), 'main', 'customers', 'webhook:e', 1, 'system', 'succeeded', now(), 'r', '{}' FROM generate_series(1, 50000);
            INSERT INTO portaqor.webhook_delivery (id, environment, site, endpoint, event_type, body, job_id, created_at)
            SELECT gen_random_uuid(), 'main', 'customers', 'e', 't', '{}', id, now() - interval '1 year' FROM portaqor.job;
            ANALYZE portaqor.job; ANALYZE portaqor.webhook_delivery
            """);
        var task = Task(test, "webhook_delivery");

        var plan = (string)(await test.ScalarAsync(
            "EXPLAIN (FORMAT JSON) " + task.Statement,
            new NpgsqlParameter<TimeSpan> { TypedValue = TimeSpan.FromDays(30) }, new NpgsqlParameter<int> { TypedValue = 1000 }))!;

        using var document = JsonDocument.Parse(plan);
        var onJobs = Nodes(document.RootElement[0].GetProperty("Plan"))
            .Where(node => node.TryGetProperty("Relation Name", out var name) && name.GetString() == "job").ToArray();
        Assert.NotEmpty(onJobs);
        Assert.All(onJobs, node => Assert.True(node.TryGetProperty("Index Cond", out _), plan));
    }

    private static IEnumerable<JsonElement> Nodes(JsonElement node) =>
        node.TryGetProperty("Plans", out var plans) ? plans.EnumerateArray().SelectMany(Nodes).Prepend(node) : [node];

    [Fact]
    public async Task A_full_batch_asks_for_the_next_and_the_other_instance_does_nothing()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        await test.ExecuteAsync("INSERT INTO portaqor.log_entry (at, level, category, event_id, message) SELECT now() - interval '1 year', 2, 'c', 1, 'm' FROM generate_series(1, 2500)");
        var task = Task(test, "log_entry");

        await using (var other = await test.Database.OpenAsync(Token))
        await using (await other.BeginTransactionAsync(Token))
        {
            await using var elect = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({AdvisoryLocks.Space}, {task.Lock})", other);
            await elect.ExecuteNonQueryAsync(Token);
            Assert.False(await task.RunBatchAsync(Token));
        }

        Assert.Equal(1500L, await test.ScalarAsync("SELECT count(*) FROM portaqor.log_entry"));
        Assert.True(await task.RunBatchAsync(Token));
        Assert.False(await task.RunBatchAsync(Token));
        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.log_entry"));
    }

    [Fact]
    public async Task The_runner_repeats_full_batches_and_survives_a_failing_task()
    {
        using var test = new TestDatabase("Host=unused.example.com");
        var good = new CountingTask(2);
        var bad = new CountingTask(0);
        var startup = new StartupState();
        using var runner = new RetentionRunner([bad, good], test.Database, startup, TimeProvider.System, NullLogger<RetentionRunner>.Instance);

        await runner.StartAsync(Token);
        await System.Threading.Tasks.Task.Delay(100, Token);
        Assert.Equal(0, good.Runs + bad.Runs);
        startup.Complete([]);

        // Two full batches, and later rounds of one.
        await Eventually.TrueAsync(() => good.Runs >= 5 && bad.Runs >= 3);
        await runner.StopAsync(Token);
        Assert.False(good.Overlapped);
    }

    private static RetentionTable Table(string name) => TableRetention.Tables.Single(table => table.Name == name);

    private static TableRetention Task(TestDatabase test, string name) => new(test.Database, test.Settings.Retention, Table(name));

    private static async Task CheckAsync(TestDatabase test, RetentionTable table, TimeSpan age)
    {
        // Contact and environment do not matter here.
        await SampleRows.InsertAsync(test, "main", Guid.NewGuid(), "x");
        var rows = (long)(await test.ScalarAsync($"SELECT count(*) FROM portaqor.{table.Name}"))!;
        var task = Task(test, table.Name);

        await SetAgeAsync(age - TimeSpan.FromMinutes(1));
        await task.RunBatchAsync(Token);
        Assert.Equal((table.Name, rows), (table.Name, (long)(await test.ScalarAsync($"SELECT count(*) FROM portaqor.{table.Name}"))!));

        await SetAgeAsync(age + TimeSpan.FromSeconds(1));
        await task.RunBatchAsync(Token);
        Assert.Equal((table.Name, 0L), (table.Name, (long)(await test.ScalarAsync($"SELECT count(*) FROM portaqor.{table.Name}"))!));

        Task SetAgeAsync(TimeSpan value) => test.ExecuteAsync($"UPDATE portaqor.{table.Name} SET {table.Column} = now() - $1", new NpgsqlParameter<TimeSpan> { TypedValue = value });
    }

    /// <param name="full">How many batches are full at first. 0: it always fails.</param>
    private sealed class CountingTask(int full) : IRetentionTask
    {
        private int _runs;
        private int _inside;

        public string Name => "test";

        public int Lock => 99;

        public TimeSpan Every => TimeSpan.FromMilliseconds(50);

        public int Runs => Volatile.Read(ref _runs);

        public bool Overlapped { get; private set; }

        public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _inside) > 1) Overlapped = true;
            await System.Threading.Tasks.Task.Yield();
            Interlocked.Decrement(ref _inside);
            var run = Interlocked.Increment(ref _runs);
            return full == 0 ? throw new InvalidOperationException("bad") : run <= full;
        }
    }
}
