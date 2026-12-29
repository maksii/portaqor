using System.Globalization;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>Which job runs next, and which must wait.</summary>
public sealed class QueueTests(PostgresFixture postgres)
{
    internal sealed class Evaluator : IAccessEvaluator
    {
        public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) => Task.FromResult(AccessAnswer.Allow());
    }

    private static void Sleeper(PortaqorBuilder p) => p.Job<Note, Answer>("sleep").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (_, input, cancellationToken) =>
    {
        await Task.Delay(TimeSpan.FromMilliseconds(int.Parse(input.Text, null)), cancellationToken);
        return new Answer("");
    });

    /// <summary>Jobs of many contacts, stored at once.</summary>
    private static Task FillAsync(JobInstance instance, int count, string text, string site = "customers") => FillAsync(instance, count, _ => instance.Call(Guid.NewGuid(), site), "sleep", text);

    private static async Task FillAsync(JobInstance instance, int count, Func<int, Calls.CallState> call, string type, string text)
    {
        var starter = (IJobStarter)instance.Services.GetService(typeof(IJobStarter))!;
        for (var done = 0; done < count; done += 100)
        {
            var work = instance.Units.Begin();
            for (var number = done; number < Math.Min(count, done + 100); number++) starter.Add(work, JobStart.For(call(number), instance.Registrations.Jobs[type], new Note(text)));
            await work.CommitAsync(JobLab.Token);
        }
    }

    [Fact]
    public async Task A_slow_site_does_not_block_another()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Sleeper);
        var instance = lab.Add(new JobInstanceOptions { Workers = 8 });
        await FillAsync(instance, 2000, "60000");
        await instance.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(6L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'running'")));
        var watch = Stopwatch.StartNew();
        for (var number = 0; number < 5; number++) await lab.WaitForAsync(await instance.StartJobAsync("sleep", new Note("1"), Guid.NewGuid(), "partners"), "succeeded", TimeSpan.FromSeconds(1));
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        // It never gets more than its share of all slots.
        Assert.Equal(6L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'running'"));
    }

    [Fact]
    public async Task Sites_take_turns_and_each_site_keeps_its_order()
    {
        var order = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("note").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((c, input, _) =>
        {
            order.Enqueue($"{c.Site.Name[0]}{input.Text}");
            return Task.FromResult(new Answer(""));
        }));
        var instance = lab.Add(new JobInstanceOptions { Workers = 1 });
        // Six jobs of one site came first.
        foreach (var site in new[] { "customers", "partners", "staff" })
        {
            for (var number = 0; number < (site == "customers" ? 6 : 3); number++) await instance.StartJobAsync("note", new Note($"{number}"), Guid.NewGuid(), site);
        }

        await instance.StartAsync();
        await Eventually.TrueAsync(() => order.Count == 12);
        Assert.Equal(["c0", "p0", "s0"], order.Take(3).Order());
        Assert.Equal(["c1", "p1", "s1"], order.Skip(3).Take(3).Order());
        Assert.Equal(["c2", "p2", "s2"], order.Skip(6).Take(3).Order());
        Assert.Equal(["c3", "c4", "c5"], order.Skip(9));
    }

    [Fact]
    public async Task Visitors_get_a_part_of_the_slots_of_a_site()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Sleeper(p);
            p.Job<Note, Answer>("form").WithoutRecord("test").Allow(Rule.Custom<Evaluator>()).StartableByPages().Public(new PublicLimits(64, 30, 10, 10), input => input.Text)
                .Handle(async (_, _, cancellationToken) =>
                {
                    await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
                    return new Answer("");
                });
        });
        var instance = lab.Add(new JobInstanceOptions { Workers = 40 });
        var share = instance.Settings.Workers.RunningPublicPerSite;
        await FillAsync(instance, share + 20, _ => instance.Call(key: RandomNumberGenerator.GetBytes(32)), "form", "x");
        await instance.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(share, (int)await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'running'")));
        await lab.WaitForAsync(await instance.StartJobAsync("sleep", new Note("1"), Guid.NewGuid()), "succeeded", TimeSpan.FromSeconds(1.5));
        Assert.Equal(share, (int)await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'running'"));
    }

    [Fact]
    public async Task Interrupted_work_goes_before_new_work()
    {
        var order = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("note").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go").Handle(async (c, input, cancellationToken) =>
        {
            if (input.Text == "first") await c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), cancellationToken);
            order.Enqueue(input.Text);
            if (input.Text == "long") await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            return new Answer("");
        }));
        var instance = await lab.StartAsync(new JobInstanceOptions { Workers = 1 });
        var contact = Guid.NewGuid();
        var first = await instance.StartJobAsync("note", new Note("first"), contact);
        await lab.WaitForAsync(first, "waiting");
        await lab.WaitForAsync(await instance.StartJobAsync("note", new Note("long"), Guid.NewGuid()), "running");
        for (var number = 0; number < 3; number++) await instance.StartJobAsync("note", new Note($"{number}"), Guid.NewGuid());
        await instance.Call(contact).Jobs.SendInputAsync(first, "go", new Note(""), JobLab.Token);
        await Eventually.TrueAsync(() => order.Count == 5);
        Assert.Equal(["long", "first", "0", "1", "2"], order);
    }

    [Fact]
    public async Task A_newer_job_waits_for_an_instance_that_knows_it()
    {
        static Action<PortaqorBuilder> Build(int version) => p =>
        {
            var job = p.Job<Note, Answer>("order", version).WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go");
            // The first version had another name for the text.
            if (version == 2) job.FromVersion(1, old => new JsonObject { ["text"] = $"converted {old["text"]}" });
            job.Handle(async (c, input, cancellationToken) =>
            {
                if (input.Text.Contains("wait", StringComparison.Ordinal)) await c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), cancellationToken);
                return new Answer($"v{version} {input.Text}");
            });
        };
        await using var lab = await JobLab.CreateAsync(postgres, Build(1));
        var ada = Guid.NewGuid();
        var old = lab.Add();
        var newer = lab.Add(new JobInstanceOptions { Register = Build(2) });
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, job_slots, job_types) VALUES ($1, 'old', '1', '{Worker}', 4, '{order:1}')", old.Id);
        var waiting = await old.StartJobAsync("order", new Note("wait"), ada);
        var unknown = await newer.StartJobAsync("order", new Note("new"), ada);
        await lab.ExecuteAsync("UPDATE portaqor.job SET job_type = 'gone' WHERE id = $1", await old.StartJobAsync("order", new Note("gone"), ada));
        await old.StartAsync();
        await lab.WaitForAsync(waiting, "waiting");
        var notices = (Notices)old.Services.GetService(typeof(Notices))!;
        await Eventually.TrueAsync(() => notices.Current.Count(notice => notice.Source == "jobs/unknown") == 2, what: "the notice for staff");
        Assert.Contains(notices.Current, notice => notice.Text.Contains("No active instance supports order version 2 on main/customers. 1 job is waiting. Oldest job queued at", StringComparison.Ordinal));
        Assert.Contains(notices.Current, notice => notice.Text.Contains("No active instance supports gone version 1 on main/customers. 1 job is waiting. Oldest job queued at", StringComparison.Ordinal));
        Assert.Equal(["queued 0 0"], await lab.ListAsync("SELECT state, attempt, failures FROM portaqor.job WHERE id = $1", unknown));

        // The upgrade: the new instance starts, then the old one stops. A job that waited goes on in the new version.
        await newer.StartAsync();
        await lab.WaitForAsync(unknown, "succeeded");
        await old.StopAsync();
        await newer.Call(ada).Jobs.SendInputAsync(waiting, "go", new Note(""), JobLab.Token);
        await lab.WaitForAsync(waiting, "succeeded");
        Assert.Equal(["v2 converted wait", "v2 new"], await lab.ListAsync("SELECT result->>'text' FROM portaqor.job WHERE state = 'succeeded' ORDER BY 1"));
    }

    [Fact]
    public async Task Work_of_an_environment_that_was_never_checked_waits()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Sleeper);
        var instance = await lab.StartAsync(new JobInstanceOptions { Unchecked = ["other"] });
        var shop = await instance.StartJobAsync("sleep", new Note("1"), Guid.NewGuid(), "shop");
        await lab.WaitForAsync(await instance.StartJobAsync("sleep", new Note("1"), Guid.NewGuid()), "succeeded");
        await Task.Delay(500, JobLab.Token);
        Assert.Equal(["queued 0"], await lab.ListAsync("SELECT state, attempt FROM portaqor.job WHERE id = $1", shop));
        await lab.StartAsync();
        await lab.WaitForAsync(shop, "succeeded");
    }

    [Fact]
    public async Task An_instance_without_the_worker_role_runs_nothing()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Sleeper);
        var instance = await lab.StartAsync(new JobInstanceOptions { Settings = new Dictionary<string, string?> { ["Portaqor:Workers:Roles:0"] = "Api" } });
        var job = await instance.StartJobAsync("sleep", new Note("1"), Guid.NewGuid());
        await Task.Delay(700, JobLab.Token);
        Assert.Equal("queued", await lab.StateAsync(job));
    }

    [Fact]
    public async Task A_paused_service_runs_only_what_staff_release()
    {
        var runs = new ConcurrentQueue<string>();
        void Register(PortaqorBuilder p)
        {
            foreach (var name in new[] { "import", "export", "report" })
            {
                p.Job<Note, Answer>(name).WithoutRecord("test").Allow(Rule.Any(Rule.SignedIn(), Rule.Systems())).Input<Note>("go").Handle((_, input, _) =>
                {
                    runs.Enqueue($"{name} {input.Text}");
                    return Task.FromResult(new Answer(""));
                });
            }

            p.Schedule("often", "* * * * *", "Etc/UTC").Starts("report", new Note("by schedule")).MissedRuns(Missed.RunOnce).OnSites("customers");
        }

        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var ada = Guid.NewGuid();
        var before = lab.Add();
        var queued = await before.StartJobAsync("import", new Note("queued"), ada);
        var running = await before.StartJobAsync("import", new Note("running"), ada);
        var waiting = await before.StartJobAsync("import", new Note("waiting"), ada);
        var discarded = await before.StartJobAsync("export", new Note("queued"), ada);
        var untouched = await before.StartJobAsync("report", new Note("queued"), ada);
        // As a backup under load contains them, restored much later.
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'running', attempt = 1, worker_id = gen_random_uuid(), lease_until = now() - interval '1 day' WHERE id = $1", running);
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'waiting', attempt = 1, wait_name = 'go', wait_deadline = now() - interval '1 hour' WHERE id = $1", waiting);
        await lab.ExecuteAsync("INSERT INTO portaqor.schedule (environment, site, name, definition_hash, definition_seen_at, cron, time_zone, next_due_at) VALUES ('main', 'customers', 'often', '\\x00', now() - interval '1 day', '* * * * *', 'Etc/UTC', now() - interval '1 day')");

        var paused = await lab.StartAsync(new JobInstanceOptions { Settings = new Dictionary<string, string?> { ["Portaqor:Paused"] = "true" } });
        var stopped = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        // Still accepted, and waits.
        var added = await paused.StartJobAsync("export", new Note("added"), ada);
        var late = await paused.StartJobAsync("report", new Note("accepted after the restore"), ada);
        await Task.Delay(TimeSpan.FromSeconds(2.5), JobLab.Token);
        Assert.Empty(runs);
        Assert.Equal(["queued 5", "running 1", "waiting 1"], await lab.ListAsync("SELECT state, count(*) FROM portaqor.job GROUP BY 1 ORDER BY 1"));

        var (code, list) = await RunAsync(paused, "list");
        Assert.Equal(0, code);
        Assert.Contains("main/customers  import  running  1 jobs", list, StringComparison.Ordinal);
        Assert.Contains("main/customers  export  queued  2 jobs", list, StringComparison.Ordinal);
        Assert.Equal("1 jobs of type report on main/customers: discarded.", (await RunAsync(paused, "discard", "--site", "customers", "--type", "report", "--before", stopped)).Output.Trim());
        Assert.Equal("queued", await lab.StateAsync(late));
        Assert.Equal("3 jobs of type import on main/customers: released.", (await RunAsync(paused, "release", "--site", "customers", "--type", "import")).Output.Trim());
        Assert.Contains(", released", (await RunAsync(paused, "list")).Output, StringComparison.Ordinal);

        await lab.WaitForAsync(queued, "succeeded");
        // The lost worker of the released group is noticed now, and its missed deadline as well.
        await lab.WaitForAsync(running, "succeeded");
        Assert.Equal(1, await lab.ScalarAsync<int>("SELECT failures FROM portaqor.job WHERE id = $1", running));
        await lab.WaitForAsync(waiting, "failed");
        Assert.Equal(["cancelled discarded_after_restore"], await lab.ListAsync("SELECT state, error_code FROM portaqor.job WHERE id = $1", untouched));
        Assert.Equal(["queued", "queued"], [await lab.StateAsync(discarded), await lab.StateAsync(added)]);
        Assert.Equal(["import queued", "import running"], runs.Order());
        Assert.Equal(["work discard report command", "work release import command"],
            await lab.ListAsync("SELECT operation, originator_name FROM portaqor.audit_entry WHERE originator_kind = 'staff' ORDER BY 1"));
        // Without the setting everything goes on.
        await paused.StopAsync();
        await lab.StartAsync();
        await lab.WaitForAsync(added, "succeeded");
        await Eventually.TrueAsync(() => runs.Contains("report by schedule"));

        static async Task<(int Code, string Output)> RunAsync(JobInstance instance, params string[] arguments)
        {
            using var output = new StringWriter();
            var commands = (IEnumerable<IPortaqorCommand>)instance.Services.GetService(typeof(IEnumerable<IPortaqorCommand>))!;
            return (await CommandLine.RunAsync(commands, "work", arguments, output, output, JobLab.Token), output.ToString());
        }
    }

    [Fact]
    public async Task Jobs_move_only_between_the_documented_states()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("note").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go").Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var instance = lab.Add();
        var worker = Guid.NewGuid();
        string[] states = ["queued", "running", "waiting", "succeeded", "partly_succeeded", "failed", "cancelled", "denied"];
        var control = (IJobControl)instance.Services.GetService(typeof(IJobControl))!;
        var workers = new Dictionary<string, Action<UnitOfWork, Guid>>();
        foreach (var final in states.Skip(3))
            workers[$"end as {final}"] = (work, id) => work.Add(WorkPhase.Write, JobSql.Finish, [DbValue.Of(id), DbValue.Of(final), DbValue.Json(null), DbValue.Of((string?)null), DbValue.Json(null), DbValue.Of(1), DbValue.Json(null)]);
        workers["fail"] = (work, id) => work.Add(WorkPhase.Write, JobSql.Failed, [DbValue.Of(id), DbValue.Of("failed"), DbValue.Json(null), DbValue.Of(TimeSpan.Zero), DbValue.Of(1)]);
        workers["give back"] = (work, id) => work.Add(WorkPhase.Write, JobSql.GiveBack, [DbValue.Of(id), DbValue.Of(TimeSpan.Zero), DbValue.Of("test"), DbValue.Of(1)]);
        workers["wait"] = (work, id) => work.Add(WorkPhase.Write, JobSql.Wait, [DbValue.Of(id), DbValue.Of("go"), DbValue.Of("go#1"), DbValue.Of(TimeSpan.FromMinutes(1)), DbValue.Of(1), DbValue.Of(false), DbValue.Of(false)]);
        workers["delay"] = (work, id) => work.Add(WorkPhase.Write, JobSql.Delay, [DbValue.Of(id), DbValue.Of("#1"), DbValue.Of(TimeSpan.FromMinutes(1)), DbValue.Of(1)]);

        var moves = new List<string>();
        foreach (var state in states)
        {
            foreach (var (name, add) in workers) await MoveAsync(state, name, id => TryAsync(work => add(work, id), new JobLease(id, 1, worker)));
            await MoveAsync(state, "cancel", id => TryAsync(work => control.Cancel(work, id, "staff:1")));
            await MoveAsync(state, "start again", id => TryAsync(work => control.Retry(work, id, "staff:1")));
            await MoveAsync(state, "answer", id => TryAsync(work => JobControl.AddInput(work, id, "go", "{}"u8.ToArray(), new Originator(OriginatorKind.Contact, Guid.NewGuid()))));
            await MoveAsync(state, "sweep", async id =>
            {
                await lab.ExecuteAsync("UPDATE portaqor.job SET lease_until = now() - interval '1 second' WHERE id = $1 AND state = 'running'", id);
                await lab.ExecuteAsync("UPDATE portaqor.job SET wait_deadline = now() - interval '1 second' WHERE id = $1 AND state = 'waiting'", id);
                await instance.Database.QueryAsync(EngineSql.SweepLeases, [DbValue.Of(false)], reader => 0, JobLab.Token);
                await instance.Database.QueryAsync(EngineSql.ContinueWaits, [DbValue.Of(false)], reader => 0, JobLab.Token);
                await instance.Database.QueryAsync(EngineSql.SweepWaits, [DbValue.Of(false)], reader => 0, JobLab.Token);
            });
            await MoveAsync(state, "sweep without an answer", async id =>
            {
                await lab.ExecuteAsync("UPDATE portaqor.job SET wait_deadline = 'infinity', wait_continue_at = now() - interval '1 second', wait_continue = 'go#1' WHERE id = $1 AND state = 'waiting'", id);
                await instance.Database.QueryAsync(EngineSql.SweepWaits, [DbValue.Of(false)], reader => 0, JobLab.Token);
                await instance.Database.QueryAsync(EngineSql.ContinueWaits, [DbValue.Of(false)], reader => 0, JobLab.Token);
            });
        }

        // Every move that happened. The claim, from queued to running, is in every other test.
        string[] documented =
            [
                "queued: cancel -> cancelled",
                "running: answer -> running", "running: cancel -> running", "running: end as cancelled -> cancelled", "running: end as denied -> denied", "running: end as failed -> failed",
                "running: end as partly_succeeded -> partly_succeeded", "running: end as succeeded -> succeeded", "running: fail -> queued", "running: give back -> queued", "running: sweep -> queued",
                "running: wait -> waiting", "running: delay -> queued",
                "waiting: answer -> queued", "waiting: cancel -> cancelled", "waiting: sweep -> failed", "waiting: sweep without an answer -> queued",
                "queued: answer -> queued", "failed: start again -> queued",
            ];
        Assert.Equal(documented.Order(), moves.Order());

        async Task MoveAsync(string state, string action, Func<Guid, Task> run)
        {
            var id = await instance.StartJobAsync("note", new Note(""), Guid.NewGuid());
            await lab.ExecuteAsync("""
                UPDATE portaqor.job SET state = $2, attempt = 1, worker_id = $3, lease_until = CASE WHEN $2 = 'running' THEN now() + interval '1 minute' END,
                    wait_name = CASE WHEN $2 = 'waiting' THEN 'go' END, wait_deadline = CASE WHEN $2 = 'waiting' THEN now() + interval '1 minute' END,
                    finished_at = CASE WHEN $2 NOT IN ('queued', 'running', 'waiting') THEN now() END, revision = 7
                 WHERE id = $1
                """, id, state, worker);
            await run(id);
            var after = (await lab.ListAsync("SELECT state, revision FROM portaqor.job WHERE id = $1", id))[0].Split(' ');
            var inputs = await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_input WHERE job_id = $1", id);
            if (after[1] != "7" || inputs > 0) moves.Add($"{state}: {action} -> {after[0]}");
            else Assert.Equal(state, after[0]);
        }

        async Task TryAsync(Action<UnitOfWork> add, JobLease? lease = null)
        {
            var work = instance.Units.Begin(lease);
            add(work);
            try
            {
                await work.CommitAsync(JobLab.Token);
            }
            catch (Exception exception) when (exception is JobLostException or PortaqorException { Code: ErrorCode.Conflict })
            {
                // Refused by the statement.
            }
        }
    }
}
