using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Configuration;
using Portaqor.Storage;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>
/// Catch-up with change tracking. The consumer here keeps a copy of the table, and in the end it must be equal, whatever fails in between.
/// </summary>
public sealed class CatchUpTests(PostgresFixture postgres)
{
    private readonly TrackedTable _table = new(pageSize: 2);
    private readonly ConcurrentQueue<ChangeSet> _pages = new();
    private readonly ConcurrentDictionary<Guid, string> _copy = new();
    private readonly ConcurrentDictionary<Guid, bool> _seen = new();

    /// <summary>Runs before and after the work of the handler for each page.</summary>
    private Func<WorkContext, ChangeSet, bool, Task> _around = (_, _, _) => Task.CompletedTask;

    [Fact]
    public async Task The_first_run_reads_everything_and_the_next_ones_what_has_changed()
    {
        for (var number = 1; number <= 5; number++) _table.Set(number, $"case {number}");
        await using var world = await StartAsync();

        await RunAsync(world);

        Assert.Equal([(2, true, false), (2, true, false), (1, true, true)], _pages.Select(page => (page.Changed.Count, page.FullRead, page.IsLast)));
        IsEqual();
        Assert.True(await world.ScalarAsync<bool>("SELECT full_read_at IS NOT NULL AND NOT reading_all FROM portaqor.catch_up"));

        // While Portaqor was off
        _pages.Clear();
        _table.Set(1, "changed");
        _table.Set(2, null);
        _table.Set(6, "new");
        await RunAsync(world);

        Assert.Equal([(1, 1, false, false), (1, 0, false, true)], _pages.Select(page => (page.Changed.Count, page.Deleted.Count, page.FullRead, page.IsLast)));
        IsEqual();
        Assert.Equal(new Dictionary<string, int> { ["changed"] = 1, ["new"] = 1 }, _pages.SelectMany(page => page.Changed).CountBy(row => row.Get<string>("smp_title")!).ToDictionary());

        // Nothing has changed: the handler is not called, and the position moves on.
        _pages.Clear();
        await RunAsync(world);
        Assert.Empty(_pages);
        Assert.Equal(["succeeded", "succeeded", "succeeded"], await StatesAsync(world));
    }

    /// <summary>After a copy or restore of an environment the old position could lead past changes, so the table is read again.</summary>
    [Fact]
    public async Task Another_organization_at_the_same_address_means_reading_everything()
    {
        for (var number = 1; number <= 3; number++) _table.Set(number, $"case {number}");
        await using var world = await StartAsync();
        await RunAsync(world);
        var connection = world.Product.Services.GetRequiredService<IApplicationConnection>();
        var environment = world.Product.Services.GetRequiredService<SiteRegistry>().Primary;
        Assert.Equal(world.Dataverse.OrganizationId, (await connection.WhoAmIAsync(environment, RiftWorld.Token)).OrganizationId);
        _pages.Clear();
        _table.Questions.Clear();

        var restored = Guid.NewGuid();
        world.Dataverse.OrganizationId = restored;
        await RunAsync(world);

        Assert.All(_pages, page => Assert.True(page.FullRead));
        Assert.Null(_table.Questions[0]);
        IsEqual();
        Assert.Equal(restored, await world.ScalarAsync<Guid>("SELECT organization_id FROM portaqor.catch_up"));
        // What was learned about the old organization is forgotten, so that events of the new one are accepted.
        Assert.Equal(restored, (await connection.WhoAmIAsync(environment, RiftWorld.Token)).OrganizationId);

        // From there on only what changes.
        _pages.Clear();
        _table.Set(1, "changed");
        await RunAsync(world);
        Assert.Equal([(1, false)], _pages.Select(page => (page.Changed.Count, page.FullRead)));
        IsEqual();
    }

    [Fact]
    public async Task An_empty_table_is_told_once()
    {
        await using var world = await StartAsync();

        await RunAsync(world);
        await RunAsync(world);

        // A full read without rows means that everything is gone.
        var page = Assert.Single(_pages);
        Assert.Equal((0, 0, true, true), (page.Changed.Count, page.Deleted.Count, page.FullRead, page.IsLast));
    }

    [Fact]
    public async Task No_change_is_lost_wherever_a_run_ends()
    {
        for (var number = 1; number <= 6; number++) _table.Set(number, $"case {number}");
        await using var world = await StartAsync();
        var random = new Random(4711);
        var step = 0;

        // Every run fails once at another point: before a question, before the handler, after it, and while the position is saved.
        for (var run = 0; run < 12; run++)
        {
            if (run % 5 == 4) _table.Expire();
            var place = run % 4;
            var countdown = run % 3;
            for (var count = 0; count < 8; count++) _table.Set(random.Next(1, 9), $"change {++step}");
            _table.Before = _ =>
            {
                // Rows also change while they are read.
                _table.Set(random.Next(1, 9), random.Next(4) == 0 ? null : $"change {++step}");
                if (place == 0) FailAt();
            };
            _around = async (_, _, before) =>
            {
                if (place == (before ? 1 : 2)) FailAt();
                if (place == 3 && !before && countdown-- == 0) await world.ExecuteAsync("ALTER TABLE portaqor.catch_up ADD CONSTRAINT fails CHECK (false) NOT VALID");
            };

            await StartJobAsync(world);
            await Eventually.PassesAsync(async () =>
            {
                await world.ExecuteAsync("ALTER TABLE portaqor.catch_up DROP CONSTRAINT IF EXISTS fails");
                await HurryAsync(world);
                Assert.Equal(0, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at IS NULL"));
            }, TimeSpan.FromSeconds(30));

            // Now only what the broken run left over. A later change or full read would hide a loss, so the copy must be equal after each one.
            _table.Before = _ => { };
            _around = (_, _, _) => Task.CompletedTask;
            await RunAsync(world);
            IsEqual();

            void FailAt()
            {
                if (countdown-- == 0) throw new InvalidOperationException("The process dies here.");
            }
        }

        Assert.DoesNotContain("failed", await StatesAsync(world));
        Assert.True(await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE failures > 0") >= 8);
    }

    [Fact]
    public async Task An_expired_position_means_reading_everything_again()
    {
        for (var number = 1; number <= 3; number++) _table.Set(number, $"case {number}");
        await using var world = await StartAsync();
        await RunAsync(world);
        _pages.Clear();
        _table.Set(1, null);
        _table.Set(4, "new");
        _table.Expire();

        await RunAsync(world);

        Assert.All(_pages, page => Assert.True(page.FullRead));
        // A deletion is what is missing. The page tells none, or a consumer would think that these are all.
        Assert.All(_pages, page => Assert.Empty(page.Deleted));
        IsEqual();
    }

    [Fact]
    public async Task A_full_read_stays_one_when_it_continues_later()
    {
        for (var number = 1; number <= 5; number++) _table.Set(number, $"case {number}");
        await using var world = await StartAsync();
        var failures = 0;
        _around = (_, page, before) => before && _pages.Count == 2 && failures++ == 0 ? throw new InvalidOperationException("The process dies here.") : Task.CompletedTask;

        await RunAsync(world);

        Assert.All(_pages, page => Assert.True(page.FullRead));
        // The first page is not read again, and the second one is.
        Assert.Equal([null, "0:5:2", "0:5:2", "0:5:4"], _table.Questions);
        IsEqual();
    }

    [Fact]
    public async Task A_table_that_always_asks_to_begin_again_is_no_endless_loop()
    {
        _table.Set(1, "case 1");
        await using var world = await StartAsync();
        await RunAsync(world);
        _table.Before = marker =>
        {
            if (marker is not null) _table.Expire();
        };
        for (var number = 1; number <= 5; number++) _table.Set(number, $"case {number}");
        _table.Expire();

        await StartJobAsync(world);
        await Eventually.PassesAsync(async () =>
        {
            await HurryAsync(world);
            Assert.Equal(["failed", "succeeded"], (await StatesAsync(world)).Order());
        }, TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Steps_count_for_each_page_and_never_for_other_content()
    {
        for (var number = 1; number <= 4; number++) _table.Set(number, $"case {number}");
        await using var world = await StartAsync();
        var stepped = new ConcurrentQueue<string>();
        var failures = 0;
        _around = async (context, page, before) =>
        {
            if (before) return;
            await context.StepAsync("copy", (_, _) =>
            {
                stepped.Enqueue(string.Join(',', page.Changed.Select(row => row.Get<string>("smp_title"))));
                return Task.CompletedTask;
            }, RiftWorld.Token);
            if (stepped.Count is 2 or 3 && failures++ < 2)
            {
                // The first time the page stays as it is, the second time a row in it has changed.
                if (failures == 2) _table.Set(4, "changed");
                throw new InvalidOperationException("The process dies here.");
            }
        };

        await RunAsync(world);

        // The same step name runs for each page. After a failure it does not run again, unless the page has other content.
        Assert.Equal(["case 1,case 2", "case 3,case 4", "case 3,changed"], stepped);
        IsEqual();
    }

    [Fact]
    public async Task An_interrupted_version_one_job_reuses_its_original_checkpoint()
    {
        _table.Set(1, "old");
        await using var world = await StartAsync();
        var row = _table.Rows.Single().Key;
        var step = Convert.ToHexStringLower(Pipeline.KeyHash.Of($"1|{row:D}1")) + "/copy";
        var resumed = new ConcurrentQueue<int>();
        _around = async (context, _, before) =>
        {
            if (before) resumed.Enqueue(await context.StepAsync("copy", (_, _) => Task.FromResult(0), RiftWorld.Token));
        };

        // Version 1 stored only the marker, row IDs and versions in the step key.
        await world.ExecuteAsync("""
            WITH old AS (
                INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, reference, attempt)
                VALUES (gen_random_uuid(), 'main', 'customers', 'catchup:cases', 1, 'schedule', 'catchup:cases', 'TEST-TEST', 1)
                RETURNING id
            )
            INSERT INTO portaqor.job_step (job_id, name, attempt, result, duration_ms) SELECT id, $1, 1, '42', 1 FROM old
            """, step);
        await world.WaitForJobsAsync("succeeded", 1);

        Assert.Equal([42], resumed);
        Assert.Equal(1L, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_step"));
    }

    [Fact]
    public async Task A_saved_incremental_step_cannot_replace_a_full_read_after_the_position_expires()
    {
        _table.Set(1, "old");
        await using var world = await StartAsync();
        await RunAsync(world);
        _table.Questions.Clear();

        // One row changed. The incremental and full reads end at the same marker with the same row and version.
        _table.Set(1, "new");
        var applied = new ConcurrentQueue<bool>();
        var failed = false;
        _around = async (context, page, before) =>
        {
            if (before) return;
            await context.StepAsync("copy", (_, _) =>
            {
                applied.Enqueue(page.FullRead);
                return Task.CompletedTask;
            }, RiftWorld.Token);
            if (failed) return;
            failed = true;
            _table.ExpireBeforeCurrent();
            throw new InvalidOperationException("The worker stopped before saving the position.");
        };

        await RunAsync(world);

        Assert.Equal(["succeeded", "succeeded"], await StatesAsync(world));
        Assert.Equal(["1", "1", null], _table.Questions);
        Assert.Equal([false, true], applied);
    }

    private void IsEqual() => Assert.Equal(_table.Rows.OrderBy(row => row.Key), _copy.OrderBy(row => row.Key));

    private async Task HandleAsync(WorkContext context, ChangeSet page, CancellationToken cancellationToken)
    {
        _pages.Enqueue(page);
        await _around(context, page, true);
        foreach (var row in page.Changed) (_copy[row.Id], _seen[row.Id]) = (row.Get<string>("smp_title")!, true);
        foreach (var id in page.Deleted) _copy.TryRemove(id, out _);
        if (page.IsLast)
        {
            if (page.FullRead)
            {
                foreach (var id in _copy.Keys.Where(id => !_seen.ContainsKey(id))) _copy.TryRemove(id, out _);
            }
        }

        await _around(context, page, false);
        if (page.IsLast) _seen.Clear();
    }

    private static async Task<List<string>> StatesAsync(RiftWorld world) =>
        [.. (await world.ScalarAsync<string[]>("SELECT array_agg(state ORDER BY created_at) FROM portaqor.job"))];

    private static Task HurryAsync(RiftWorld world) => world.ExecuteAsync("UPDATE portaqor.job SET run_after = now() - interval '5 seconds' WHERE state = 'queued'");

    private static async Task StartJobAsync(RiftWorld world)
    {
        var work = world.Product.Services.GetRequiredService<WorkUnits>().Begin();
        world.Product.Services.GetRequiredService<IJobControl>().RunSchedule(work, "catchup:cases");
        await work.CommitAsync(RiftWorld.Token);
    }

    private static async Task RunAsync(RiftWorld world)
    {
        await StartJobAsync(world);
        await Eventually.PassesAsync(async () =>
        {
            await HurryAsync(world);
            Assert.Equal(0, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at IS NULL"));
        }, TimeSpan.FromSeconds(20));
    }

    private async Task<RiftWorld> StartAsync()
    {
        var world = await RiftWorld.StartAsync(
            postgres, p => p.CatchUp("cases", "smp_case").Reads("smp_title").Every("0 3 1 1 *").Handle(HandleAsync), runsJobs: true, table: _table);
        await Eventually.PassesAsync(async () => Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule")), TimeSpan.FromSeconds(20));
        return world;
    }
}
