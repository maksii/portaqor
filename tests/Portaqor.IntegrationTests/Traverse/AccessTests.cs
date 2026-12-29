using System.Collections.Concurrent;
using System.Security.Cryptography;
using Npgsql;
using Portaqor.Calls;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>Who may use a job, and what a job may still do when its originator loses access.</summary>
public sealed class AccessTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.NewGuid();
    private static readonly Guid Ben = Guid.NewGuid();

    internal sealed class Evaluator : IAccessEvaluator
    {
        public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) => Task.FromResult(AccessAnswer.Allow());
    }

    /// <summary>"yes", or the code of the refusal.</summary>
    private static async Task<string> AskAsync(JobInstance instance, CallState call, Guid job, JobAction action, string? input = null)
    {
        try
        {
            var view = await ((IJobAccess)instance.Services.GetService(typeof(IJobAccess))!).FindAsync(call, job, action, input, TimeSpan.FromSeconds(30), JobLab.Token);
            Assert.Equal(job, view.Id);
            return "yes";
        }
        catch (PortaqorException exception)
        {
            return exception.Code.ToString();
        }
    }

    private static async Task<string> AskAllAsync(JobInstance instance, CallState call, Guid job, string input) =>
        $"{await AskAsync(instance, call, job, JobAction.Watch)} {await AskAsync(instance, call, job, JobAction.Cancel)} {await AskAsync(instance, call, job, JobAction.Input, input)}";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_schedule_must_pass_the_start_rule_once_before_the_handler_runs(bool allowed)
    {
        var starts = 0;
        var runs = 0;
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.Job<Note, Answer>("report").WithoutRecord("test").Allow(Rule.Systems()).AllowStart(Rule.Custom<Evaluator>())
                .Handle(async (context, _, stop) =>
                {
                    runs++;
                    await context.DelayAsync(TimeSpan.FromMilliseconds(100), stop);
                    return new Answer("done");
                });
            p.Schedule("annual", "0 0 1 1 *", "UTC").OnSites("customers").Starts("report", new Note("annual"));
        });
        lab.Access.Custom = _ => ++starts == 1 && allowed;
        var instance = await lab.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule")));
        var work = instance.Units.Begin();
        var id = ((IJobControl)instance.Services.GetService(typeof(IJobControl))!).RunSchedule(work, "annual");
        await work.CommitAsync(JobLab.Token);
        await Eventually.PassesAsync(async () => Assert.True(await lab.ScalarAsync<bool>("SELECT finished_at IS NOT NULL FROM portaqor.job WHERE id = $1", id)));
        Assert.Equal(allowed ? "succeeded" : "denied", await lab.StateAsync(id));
        Assert.Equal(allowed ? 2 : 0, runs);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task Watching_cancelling_and_answering_have_rules_of_their_own()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.Job<Note, Answer>("default").WithoutRecord("test").Allow(Rule.Roles("Buyer")).Input<Note>("go").Handle((_, _, _) => Task.FromResult(new Answer("")));
            p.Job<Note, Answer>("own").WithoutRecord("test").Allow(Rule.Roles("Buyer")).Watch(Rule.Any(Rule.Owner(), Rule.Roles("Clerk"))).Cancel(Rule.Roles("Boss"))
                .Input<Note>("go", Rule.Roles("Clerk")).Handle((_, _, _) => Task.FromResult(new Answer("")));
        });
        var instance = lab.Add();
        var (clerk, boss) = (Guid.NewGuid(), Guid.NewGuid());
        lab.Access.Roles(Ada, "customers", "Buyer");
        lab.Access.Roles(Ben, "customers", "Buyer");
        lab.Access.Roles(clerk, "customers", "Clerk");
        lab.Access.Roles(boss, "customers", "Boss");
        var plain = await instance.StartJobAsync("default", new Note(""), Ada);
        var own = await instance.StartJobAsync("own", new Note(""), Ada);

        // By default everything belongs to the owner, and nobody else, not even with the same role.
        Assert.Equal("yes yes yes", await AskAllAsync(instance, instance.Call(Ada), plain, "go"));
        foreach (var other in new[] { Ben, clerk, boss }) Assert.Equal("Denied Denied Denied", await AskAllAsync(instance, instance.Call(other), plain, "go"));
        // With own rules, each action has its own.
        Assert.Equal("yes Denied Denied", await AskAllAsync(instance, instance.Call(Ada), own, "go"));
        Assert.Equal("yes Denied yes", await AskAllAsync(instance, instance.Call(clerk), own, "go"));
        Assert.Equal("Denied yes Denied", await AskAllAsync(instance, instance.Call(boss), own, "go"));
        // An unknown input is a mistake for somebody who sees the job, and a refusal for everybody else.
        Assert.Equal("Invalid", await AskAsync(instance, instance.Call(Ada), plain, JobAction.Input, "other"));
        Assert.Equal("Denied", await AskAsync(instance, instance.Call(Ben), plain, JobAction.Input, "other"));

        // An owner who does not pass the start rule any more has lost the job.
        lab.Access.Roles(Ada, "customers");
        Assert.Equal("Denied Denied Denied", await AskAllAsync(instance, instance.Call(Ada), plain, "go"));
        Assert.Equal("Denied", await AskAsync(instance, instance.Call(Ada), own, JobAction.Watch));
        Assert.Equal("Denied", await AskAsync(instance, instance.Call(Ada), Guid.NewGuid(), JobAction.Watch));
    }

    [Fact]
    public async Task An_own_evaluator_sees_the_input_of_the_job_that_it_decides_about()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("own").WithoutRecord("test").Allow(Rule.SignedIn())
            .Watch(Rule.Any(Rule.Owner(), Rule.Custom<Evaluator>())).Cancel(Rule.Custom<Evaluator>()).Input<Note>("go", Rule.Custom<Evaluator>())
            .Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var instance = lab.Add();
        lab.Access.Custom = request => request.Input is Note { Text: "north" };
        var (north, south) = (await instance.StartJobAsync("own", new Note("north"), Ada), await instance.StartJobAsync("own", new Note("south"), Ada));

        Assert.Equal("yes yes yes", await AskAllAsync(instance, instance.Call(Ben), north, "go"));
        Assert.Equal("Denied Denied Denied", await AskAllAsync(instance, instance.Call(Ben), south, "go"));
        Assert.Equal([ScopeAnswer.Allowed, ScopeAnswer.Refused],
            (await Get<IJobAccess>(instance).DecideManyAsync(instance.Call(Ben), [north, south], TimeSpan.FromSeconds(30), JobLab.Token)).Select(answer => answer.Answer));
    }

    [Fact]
    public async Task The_watch_and_cancel_rules_read_each_input_once_but_get_their_own_copies()
    {
        const int count = 10;
        const int size = 48 * 1024;
        var owner = Rule.All(Rule.Owner(), Rule.Custom<Evaluator>());
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("own").WithoutRecord("test").Allow(Rule.Custom<Evaluator>())
            .Watch(owner).Cancel(owner).Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var starter = lab.Add();
        var expected = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var text = new string((char)('a' + i), size);
            await starter.StartJobAsync("own", new Note(text), Ada);
            expected.Add(text);
        }

        var bytes = 0;
        await using var counter = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port)
        {
            ChangeAnswers = answer => Interlocked.Add(ref bytes, answer.Length),
        };
        var page = lab.Add(new JobInstanceOptions { Port = counter.Port });
        var inputs = new ConcurrentQueue<Note>();
        lab.Access.Custom = request =>
        {
            inputs.Enqueue(Assert.IsType<Note>(request.Input));
            return true;
        };
        var access = Get<JobAccess>(page);
        var views = await access.ListAsync(page.Call(Ada), default, TimeSpan.Zero, JobLab.Token);

        Assert.Equal(count, views.Count);
        Assert.All(views, view => Assert.True(view.CanCancel));
        Assert.Equal(count * 4, inputs.Distinct(ReferenceEqualityComparer.Instance).Count());
        Assert.All(expected, text => Assert.Equal(4, inputs.Count(note => note.Text == text)));
        TestContext.Current.TestOutputHelper!.WriteLine($"PostgreSQL sent {bytes} bytes for {count} jobs and {inputs.Count} evaluations.");
        Assert.InRange(bytes, count * size, count * size * 3 / 2);

        lab.Access.Custom = _ => false;
        Assert.Empty(await access.ListAsync(page.Call(Ada), default, TimeSpan.Zero, JobLab.Token));
    }

    [Fact]
    public async Task A_job_belongs_to_its_site_and_is_shared_only_with_named_ones()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.Job<Note, Answer>("own").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go").Handle((_, _, _) => Task.FromResult(new Answer("")));
            p.Job<Note, Answer>("shared").WithoutRecord("test").Allow(Rule.SignedIn()).Watch(Rule.Any(Rule.Owner(), Rule.Roles("Clerk"))).SharedWith("partners").Input<Note>("go").OnSites("customers")
                .Handle((_, _, _) => Task.FromResult(new Answer("")));
        });
        var instance = lab.Add();
        lab.Access.Roles(Ben, "partners", "Clerk");
        lab.Access.Roles(Ben, "customers", "Clerk");
        var own = await instance.StartJobAsync("own", new Note(""), Ada);
        var shared = await instance.StartJobAsync("shared", new Note(""), Ada);
        foreach (var site in new[] { "partners", "staff", "shop" }) Assert.Equal("Denied Denied Denied", await AskAllAsync(instance, instance.Call(Ada, site), own, "go"));
        Assert.Equal("yes yes yes", await AskAllAsync(instance, instance.Call(Ada, "partners"), shared, "go"));
        foreach (var site in new[] { "staff", "shop" }) Assert.Equal("Denied Denied Denied", await AskAllAsync(instance, instance.Call(Ada, site), shared, "go"));
        // Only the owner has a shared job elsewhere. A role of the other site says nothing here.
        Assert.Equal("yes", await AskAsync(instance, instance.Call(Ben), shared, JobAction.Watch));
        Assert.Equal("Denied", await AskAsync(instance, instance.Call(Ben, "partners"), shared, JobAction.Watch));

        Assert.Equal([shared, own], (await Get<JobAccess>(instance).ListAsync(instance.Call(Ada), default, TimeSpan.FromSeconds(30), JobLab.Token)).Select(job => job.Id));
        Assert.Empty(await Get<JobAccess>(instance).ListAsync(instance.Call(Ben), default, TimeSpan.FromSeconds(30), JobLab.Token));
        Assert.Empty(await Get<JobAccess>(instance).ListAsync(instance.Call(Ada, "staff"), default, TimeSpan.FromSeconds(30), JobLab.Token));
    }

    [Fact]
    public async Task A_visitor_needs_the_key_of_the_job()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("form").WithoutRecord("test").Allow(Rule.Custom<Evaluator>()).StartableByPages().Input<Note>("go")
            .Public(new PublicLimits(64, 30, 10, 10), input => input.Text).Handle((_, _, _) => Task.FromResult(new Answer("done"))));
        var instance = lab.Add();
        var (key, other) = (RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
        var job = await instance.StartJobAsync("form", new Note(""), instance.Call(key: key));
        var second = await instance.StartJobAsync("form", new Note(""), instance.Call(key: other));
        Assert.Equal("yes yes yes", await AskAllAsync(instance, instance.Call(key: key), job, "go"));
        // Not with the key of another job, not without one, not on another site, and not as a contact.
        Assert.Equal("Denied Denied Denied", await AskAllAsync(instance, instance.Call(key: other), job, "go"));
        Assert.Equal("Denied Denied Denied", await AskAllAsync(instance, instance.Call(key: key), second, "go"));
        Assert.Equal("Denied Denied Denied", await AskAllAsync(instance, instance.Call(), job, "go"));
        Assert.Equal("Denied Denied Denied", await AskAllAsync(instance, instance.Call(key: key, site: "partners"), job, "go"));
        Assert.Equal("Denied Denied Denied", await AskAllAsync(instance, instance.Call(Ada), job, "go"));

        // The key ends some time after the job.
        await lab.StartAsync();
        await lab.WaitForAsync(job, "succeeded");
        Assert.Equal("yes", await AskAsync(instance, instance.Call(key: key), job, JobAction.Watch));
        await lab.ExecuteAsync("UPDATE portaqor.job SET finished_at = now() - $2 WHERE id = $1", job, instance.Settings.Retention.VisitorJobKeys + TimeSpan.FromMinutes(1));
        Assert.Equal("Denied", await AskAsync(instance, instance.Call(key: key), job, JobAction.Watch));
    }

    [Fact]
    public async Task Checking_access_does_not_fetch_the_result_of_a_job()
    {
        var result = new string('x', 32 * 1024);
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("form").WithoutRecord("test").Allow(Rule.Custom<Evaluator>()).StartableByPages().Input<Note>("go")
            .Public(new PublicLimits(64, 30, 10, 10), input => input.Text).Handle((_, _, _) => Task.FromResult(new Answer(result))));
        // Only the page instance goes through the counter. Its background loops never start.
        var bytes = 0;
        await using var counter = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port)
        {
            ChangeAnswers = answer => Interlocked.Add(ref bytes, answer.Length),
        };
        var page = lab.Add(new JobInstanceOptions { Port = counter.Port });
        var worker = await lab.StartAsync();
        var key = RandomNumberGenerator.GetBytes(32);
        var job = await worker.StartJobAsync("form", new Note(""), worker.Call(key: key));
        await lab.WaitForAsync(job, "succeeded");

        var access = Get<JobAccess>(page);
        var visitor = page.Call(key: key);
        var view = await access.FindAsync(visitor, job, JobAction.Watch, null, TimeSpan.Zero, JobLab.Token);
        Assert.Equal(result, view.Wire.GetProperty("result").GetProperty("text").GetString());
        Assert.True(Interlocked.Exchange(ref bytes, 0) >= result.Length);

        var answers = await access.DecideManyAsync(visitor, [job], TimeSpan.Zero, JobLab.Token);
        Assert.Equal(ScopeAnswer.Allowed, Assert.Single(answers).Answer);
        var stream = Interlocked.Exchange(ref bytes, 0);
        await access.RequireKeyAsync(visitor, job, JobLab.Token);
        var precheck = Interlocked.Exchange(ref bytes, 0);
        Assert.True((await access.FindAsync(visitor, job, JobAction.Cancel, null, TimeSpan.Zero, JobLab.Token)).IsFinished);
        var cancel = Interlocked.Exchange(ref bytes, 0);
        Assert.True((await access.FindAsync(visitor, job, JobAction.Input, "go", TimeSpan.Zero, JobLab.Token)).IsFinished);
        var input = Interlocked.Exchange(ref bytes, 0);

        TestContext.Current.TestOutputHelper!.WriteLine($"PostgreSQL sent {stream} bytes for the stream, {precheck} for the key, {cancel} for cancellation and {input} for input.");
        Assert.All(new[] { stream, precheck, cancel, input }, count => Assert.InRange(count, 1, result.Length - 1));
    }

    [Fact]
    public async Task An_outage_is_no_answer()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("own").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var instance = lab.Add();
        var job = await instance.StartJobAsync("own", new Note(""), Ada);
        var access = Get<IJobAccess>(instance);
        async Task<ScopeAnswer[]> DecideAsync(CallState call) =>
            [.. (await access.DecideManyAsync(call, [job, Guid.NewGuid()], TimeSpan.FromSeconds(30), JobLab.Token)).Select(answer => answer.Answer)];

        Assert.Equal([ScopeAnswer.Allowed, ScopeAnswer.Refused], await DecideAsync(instance.Call(Ada)));
        Assert.Equal([ScopeAnswer.Refused, ScopeAnswer.Refused], await DecideAsync(instance.Call(Ben)));
        lab.Access.IsDown = true;
        Assert.Equal([ScopeAnswer.Unknown, ScopeAnswer.Refused], await DecideAsync(instance.Call(Ada)));
        Assert.Equal("Unavailable", await AskAsync(instance, instance.Call(Ada), job, JobAction.Watch));
    }

    [Fact]
    public async Task Access_that_ends_during_a_run_ends_the_job()
    {
        var after = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.Job<Note, Answer>("wait").WithoutRecord("test").Allow(Rule.Roles("Buyer")).Handle(async (c, input, cancellationToken) =>
            {
                try
                {
                    // Never reports anything.
                    await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    try
                    {
                        await c.StepAsync("late", (_, _) => Task.FromResult(1), CancellationToken.None);
                        after.Enqueue("a step was stored");
                    }
                    catch (Exception exception)
                    {
                        after.Enqueue(exception.GetType().Name);
                    }

                    throw;
                }

                return new Answer("");
            });
        });
        lab.Access.Roles(Ada, "customers", "Buyer");
        lab.Access.Roles(Ben, "customers", "Buyer");
        var instance = await lab.StartAsync();
        var lost = await instance.StartJobAsync("wait", new Note(""), Ada);
        var inactive = await instance.StartJobAsync("wait", new Note(""), Ben);
        await lab.WaitForAsync(lost, "running");
        await lab.WaitForAsync(inactive, "running");
        // Asked again and again, and never with facts that are too old.
        await Eventually.TrueAsync(() => lab.Access.Asked.Count(question => question.Label == "job wait") >= 6);
        Assert.All(lab.Access.Asked, question => Assert.InRange(question.MaxAge, TimeSpan.Zero, TimeSpan.FromSeconds(30)));
        Assert.Equal(["running", "running"], [await lab.StateAsync(lost), await lab.StateAsync(inactive)]);
        lab.Access.Roles(Ada, "customers");
        lab.Access.Inactive[Ben] = true;
        await lab.WaitForAsync(lost, "denied", TimeSpan.FromSeconds(2.5));
        await lab.WaitForAsync(inactive, "denied", TimeSpan.FromSeconds(2.5));
        Assert.Equal(["started", "denied"], await lab.TimelineAsync(lost));
        Assert.Equal(2, after.Count);
        Assert.DoesNotContain("a step was stored", after);
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_step"));
    }

    /// <summary>A handler that sees the stop at once could store a step when it was told before its context was closed.</summary>
    [Fact]
    public async Task Nothing_leaves_a_job_from_the_moment_it_hears_that_access_has_ended()
    {
        // One job each, because a contact has only a share of the workers. A site has one too, so there are more workers than jobs.
        Guid[] contacts = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        var after = new ConcurrentQueue<string>();
        var running = 0;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("spin").WithoutRecord("test").Allow(Rule.Roles("Buyer")).Handle((c, _, cancellationToken) =>
        {
            // No faster way to notice it. On a thread of its own, so that the threads of the engine stay free.
            return Task.Factory.StartNew(() =>
            {
                // Once before, so that it is compiled and quick when it counts.
                c.PartlySucceeded([]);
                Interlocked.Increment(ref running);
                while (!cancellationToken.IsCancellationRequested) Thread.SpinWait(1);
                try
                {
                    c.PartlySucceeded([]);
                    after.Enqueue("open");
                }
                catch (PortaqorException exception)
                {
                    after.Enqueue(exception.Code.ToString());
                }

                cancellationToken.ThrowIfCancellationRequested();
                return new Answer("");
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }));
        foreach (var contact in contacts) lab.Access.Roles(contact, "customers", "Buyer");
        var instance = await lab.StartAsync(new JobInstanceOptions { Workers = 8 });
        var jobs = new List<Guid>();
        foreach (var contact in contacts) jobs.Add(await instance.StartJobAsync("spin", new Note(""), contact));
        await Eventually.TrueAsync(() => Volatile.Read(ref running) == contacts.Length);
        foreach (var contact in contacts) lab.Access.Roles(contact, "customers");
        foreach (var job in jobs) await lab.WaitForAsync(job, "denied", TimeSpan.FromSeconds(10));
        Assert.Equal(Enumerable.Repeat("Denied", contacts.Length), after);
    }

    [Fact]
    public async Task Access_is_checked_before_every_attempt_and_every_resume()
    {
        var runs = 0;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("wait").WithoutRecord("test").Allow(Rule.Roles("Buyer")).Input<Note>("go", Rule.Roles("Clerk"))
            .Handle(async (c, _, cancellationToken) =>
            {
                Interlocked.Increment(ref runs);
                return new Answer((await c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), cancellationToken)).Value.Text);
            }));
        lab.Access.Roles(Ben, "customers", "Clerk");
        var instance = lab.Add();
        // Taken away while the job is in the queue.
        lab.Access.Roles(Ada, "customers", "Buyer");
        var queued = await instance.StartJobAsync("wait", new Note(""), Ada);
        lab.Access.Roles(Ada, "customers");
        await instance.StartAsync();
        await lab.WaitForAsync(queued, "denied");
        Assert.Equal(0, runs);

        // Taken away while the job waits.
        lab.Access.Roles(Ada, "customers", "Buyer");
        var waiting = await instance.StartJobAsync("wait", new Note(""), Ada);
        await lab.WaitForAsync(waiting, "waiting");
        lab.Access.Roles(Ada, "customers");
        await instance.Call(Ben).Jobs.SendInputAsync(waiting, "go", new Note(""), JobLab.Token);
        await lab.WaitForAsync(waiting, "denied");
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task When_access_cannot_be_checked_a_job_waits_and_loses_no_attempt()
    {
        var steps = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("steps").WithoutRecord("test").Allow(Rule.SignedIn()).Attempts(1).Handle(async (c, input, cancellationToken) =>
        {
            for (var number = 0; number < 100 && !steps.Contains($"{input.Text} end"); number++)
            {
                await c.StepAsync($"{c.Attempt}.{number}", (_, _) => Task.FromResult(1), cancellationToken);
                steps.Enqueue($"{input.Text} step");
                await Task.Delay(50, cancellationToken);
            }

            return new Answer("");
        }));
        var instance = await lab.StartAsync();
        var running = await instance.StartJobAsync("steps", new Note("a"), Ada);
        await Eventually.TrueAsync(() => !steps.IsEmpty);
        lab.Access.IsDown = true;
        var queued = await instance.StartJobAsync("steps", new Note("b"), Ben);
        // The running one is held after its next check: no step gets through. Then it is given back.
        await Eventually.PassesAsync(async () => Assert.Equal(["given_back", "started"], (await lab.TimelineAsync(running)).Order()));
        Assert.Equal("access_unknown", await lab.ScalarAsync<string>("SELECT detail->>'reason' FROM portaqor.job_timeline WHERE job_id = $1 AND kind = 'given_back'", running));
        var count = steps.Count;
        await Task.Delay(400, JobLab.Token);
        Assert.Equal(count, steps.Count);
        await Eventually.PassesAsync(async () => Assert.Equal("queued", await lab.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1 AND deferrals > 0", queued)));

        lab.Access.IsDown = false;
        steps.Enqueue("a end");
        steps.Enqueue("b end");
        await Eventually.PassesAsync(async () =>
        {
            await lab.ExecuteAsync("UPDATE portaqor.job SET run_after = now() WHERE state = 'queued'");
            Assert.Equal(["succeeded 0", "succeeded 0"], await lab.ListAsync("SELECT state, failures FROM portaqor.job"));
        });
    }

    [Fact]
    public async Task A_public_rule_runs_only_when_the_job_is_started()
    {
        var attempts = 0;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("form").WithoutRecord("test").Allow(Rule.Custom<Evaluator>()).StartableByPages()
            .Public(new PublicLimits(64, 30, 10, 10), input => input.Text).Handle((_, _, _) =>
                Interlocked.Increment(ref attempts) < 3 ? throw new InvalidOperationException("again") : Task.FromResult(new Answer(""))));
        // The one-time code was used at the start.
        lab.Access.Custom = _ => false;
        var instance = await lab.StartAsync();
        var ofVisitor = await instance.StartJobAsync("form", new Note(""), instance.Call(key: RandomNumberGenerator.GetBytes(32)));
        await Eventually.PassesAsync(async () =>
        {
            await lab.ExecuteAsync("UPDATE portaqor.job SET run_after = now() - interval '5 seconds' WHERE state = 'queued'");
            Assert.Equal("succeeded", await lab.StateAsync(ofVisitor));
        });
        Assert.Equal(3, attempts);
        var active = await instance.StartJobAsync("form", new Note(""), Ben);
        await lab.WaitForAsync(active, "succeeded");
        Assert.DoesNotContain(lab.Access.Asked, question => question.Rule.StartsWith("custom", StringComparison.Ordinal));

        // A contact who used it must still be active.
        lab.Access.Inactive[Ada] = true;
        var ofContact = await instance.StartJobAsync("form", new Note(""), Ada);
        await lab.WaitForAsync(ofContact, "denied");
    }

    [Fact]
    public async Task A_schedule_checks_the_custom_rule_even_when_the_job_also_accepts_visitors()
    {
        var handled = false;
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            var service = Rule.All(Rule.Systems(), Rule.Custom<Evaluator>());
            p.Job<Note, Answer>("form").WithoutRecord("test").Allow(Rule.Any(service, Rule.Custom<QueueTests.Evaluator>()))
                .StartableByPages().Public(new PublicLimits(64, 30, 10, 10), input => input.Text).Handle((_, _, _) =>
                {
                    handled = true;
                    return Task.FromResult(new Answer(""));
                });
            p.Schedule("annual", "0 0 1 1 *", "UTC").OnSites("customers").Starts("form", new Note("annual"));
        });
        lab.Access.Custom = _ => false;
        var instance = await lab.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule")));
        var work = instance.Units.Begin();
        var job = ((IJobControl)instance.Services.GetService(typeof(IJobControl))!).RunSchedule(work, "annual");
        await work.CommitAsync(JobLab.Token);

        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE id = $1 AND finished_at IS NOT NULL", job)));
        Assert.Equal("denied", await lab.StateAsync(job));
        Assert.False(handled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_can_lose_access_to_a_public_job_before_or_during_the_attempt(bool before)
    {
        var started = new TaskCompletionSource();
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            JobCaller.Register(p, "billing", "customers");
            p.Job<Note, Answer>("form").WithoutRecord("test").Allow(Rule.Custom<Evaluator>())
                .StartableByPages().Public(new PublicLimits(64, 30, 10, 10), input => input.Text).Handle(async (_, _, stop) =>
                {
                    started.SetResult();
                    if (!before) await Task.Delay(TimeSpan.FromSeconds(5), stop);
                    return new Answer("");
                });
        });
        var instance = lab.Add(new JobInstanceOptions { Settings = JobCaller.Settings("billing") });
        var call = instance.Call(originator: new Originator(OriginatorKind.System, Name: "billing"));
        var job = await call.Jobs.StartAsync("form", new Note("review"), JobLab.Token);
        lab.Access.Custom = _ => !before && !started.Task.IsCompleted;
        await instance.StartAsync();

        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE id = $1 AND finished_at IS NOT NULL", job)));
        Assert.Equal("denied", await lab.StateAsync(job));
        Assert.Equal(!before, started.Task.IsCompleted);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Changing_public_access_does_not_transfer_an_existing_job(bool wasPublic, bool visitor)
    {
        static Action<PortaqorBuilder> Register(bool isPublic) => p =>
        {
            var form = p.Job<Note, Answer>("form").WithoutRecord("test").Allow(Rule.Custom<Evaluator>()).StartableByPages().Input<Note>("go");
            if (isPublic) form.Public(new PublicLimits(64, 30, 10, 10), input => input.Text);
            form.Handle((_, _, _) => Task.FromResult(new Answer("done")));
        };

        await using var lab = await JobLab.CreateAsync(postgres, Register(wasPublic));
        var old = lab.Add();
        var key = RandomNumberGenerator.GetBytes(32);
        CallState Caller(JobInstance instance) => visitor ? instance.Call(key: key) : instance.Call(Ada);
        var job = await old.StartJobAsync("form", new Note("application"), Caller(old));
        Assert.Equal("yes yes yes", await AskAllAsync(old, Caller(old), job, "go"));
        var current = lab.Add(new JobInstanceOptions { Register = Register(!wasPublic) });
        var call = Caller(current);
        Assert.Equal("Denied Denied Denied", await AskAllAsync(current, call, job, "go"));
        var access = Get<JobAccess>(current);
        if (visitor) await Assert.ThrowsAsync<PortaqorException>(() => access.RequireKeyAsync(call, job, JobLab.Token));
        else Assert.Empty(await access.ListAsync(call, default, TimeSpan.Zero, JobLab.Token));
        Assert.Equal(ScopeAnswer.Refused, Assert.Single(await access.DecideManyAsync(call, [job], TimeSpan.Zero, JobLab.Token)).Answer);
        await current.StartAsync();
        await lab.WaitForAsync(job, "denied");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Older_contact_jobs_keep_the_current_registration_when_the_public_flag_is_absent(bool isPublic)
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            var form = p.Job<Note, Answer>("form").WithoutRecord("test").Allow(Rule.Custom<Evaluator>()).StartableByPages();
            if (isPublic) form.Public(new PublicLimits(64, 30, 10, 10), input => input.Text);
            form.Handle((_, _, _) => Task.FromResult(new Answer("done")));
        });
        var instance = lab.Add();
        var job = await instance.StartJobAsync("form", new Note("application"), Ada);
        await lab.ExecuteAsync("UPDATE portaqor.job SET context = context - 'publicStart' WHERE id = $1", job);
        lab.Access.Custom = _ => false;
        Assert.Equal(isPublic ? "yes" : "Denied", await AskAsync(instance, instance.Call(Ada), job, JobAction.Watch));
        await instance.StartAsync();
        await lab.WaitForAsync(job, isPublic ? "succeeded" : "denied");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Changing_the_target_table_does_not_transfer_access_to_an_existing_job(bool removeTarget)
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
            p.Job<RowInput, Answer>("record").OnRecord("smp_case", input => input.Id, Privilege.Read).Allow(Rule.Baseline()).Input<Note>("go")
                .Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var old = lab.Add();
        var id = await old.StartJobAsync("record", new RowInput(Guid.NewGuid()), Ada);
        Assert.Equal("yes yes yes", await AskAllAsync(old, old.Call(Ada), id, "go"));
        var current = lab.Add(new JobInstanceOptions
        {
            Register = p =>
            {
                var job = p.Job<RowInput, Answer>("record");
                if (removeTarget) job.WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go").Handle((_, _, _) => Task.FromResult(new Answer("")));
                else job.OnRecord("smp_order", input => input.Id, Privilege.Read).Allow(Rule.Baseline()).Input<Note>("go").Handle((_, _, _) => Task.FromResult(new Answer("")));
            },
        });
        var call = current.Call(Ada);
        Assert.Equal("Denied Denied Denied", await AskAllAsync(current, call, id, "go"));
        var access = Get<JobAccess>(current);
        Assert.Empty(await access.ListAsync(call, default, TimeSpan.Zero, JobLab.Token));
        Assert.Equal(ScopeAnswer.Refused, Assert.Single(await access.DecideManyAsync(call, [id], TimeSpan.Zero, JobLab.Token)).Answer);
        await current.StartAsync();
        await lab.WaitForAsync(id, "denied");
    }

    [Fact]
    public async Task A_job_keeps_the_row_it_was_started_for()
    {
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.Job<RowInput, Answer>("record").OnRecord("smp_case", input => input.Id, Privilege.Write).Allow(Rule.SignedIn()).Handle((_, input, _) => Task.FromResult(new Answer($"{input.Id}")));
            p.Job<RowInput, Answer>("found").OnRecord("smp_case", Privilege.Read).Allow(Rule.Custom<Evaluator>()).Handle((_, _, _) => Task.FromResult(new Answer("")));
            p.Job<Note, Answer>("list").OnList("smp_case").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(new Answer("")));
        });
        var instance = lab.Add();
        var record = await instance.StartJobAsync("record", new RowInput(first), Ada);
        // The stored input now names another row, as after a wrong converter.
        var changed = await instance.StartJobAsync("record", new RowInput(first), Ada);
        await lab.ExecuteAsync("UPDATE portaqor.job SET input = jsonb_build_object('id', $2::uuid) WHERE id = $1", changed, second);
        var found = await StartFoundAsync(first);
        var other = await StartFoundAsync(second);
        lab.Access.Found = first;
        await instance.StartAsync();
        await lab.WaitForAsync(record, "succeeded");
        Assert.Equal($"{first}", await lab.ScalarAsync<string>("SELECT result->>'text' FROM portaqor.job WHERE id = $1", record));
        await lab.WaitForAsync(changed, "denied");
        await lab.WaitForAsync(found, "succeeded");
        await lab.WaitForAsync(other, "denied");

        // A list without any permission is no list.
        lab.Access.HasNoRows = true;
        await lab.WaitForAsync(await instance.StartJobAsync("list", new Note(""), Ada), "denied");
        // The owner of a job sees it only while he may read its row.
        Assert.Equal("yes", await AskAsync(instance, instance.Call(Ada), record, JobAction.Watch));
        lab.Access.RefusedRows[first] = true;
        Assert.Equal("Denied", await AskAsync(instance, instance.Call(Ada), record, JobAction.Watch));
        // A handler may have changed its input. Access to the new row cannot renew access to the original.
        var renewed = await Get<AttemptAccess>(instance).DecideAgainAsync(
            instance.Call(Ada), instance.Registrations.Jobs["record"], new RowInput(second), new RowReference("smp_case", first), JobLab.Token);
        Assert.False(renewed.IsAllowed);

        Task<Guid> StartFoundAsync(Guid row) => instance.StartJobAsync("found", new RowInput(Guid.NewGuid()), instance.Call(Ada), start => start with { Record = new RowReference("smp_case", row) });
    }

    [Fact]
    public async Task A_job_starts_no_job_and_answers_no_job_that_its_originator_may_not_use()
    {
        var codes = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.Job<Note, Answer>("strict").WithoutRecord("test").Allow(Rule.Roles("Boss")).Input<Note>("go").Handle((_, _, _) => Task.FromResult(new Answer("")));
            p.Job<RowInput, Answer>("try").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (c, input, cancellationToken) =>
            {
                await TryAsync(() => c.Jobs.StartAsync("strict", new Note(""), cancellationToken));
                await TryAsync(() => c.Jobs.SendInputAsync(input.Id, "go", new Note(""), cancellationToken));
                await TryAsync(() => c.Jobs.CancelAsync(input.Id, cancellationToken));
                return new Answer("");

                async Task TryAsync(Func<Task> run)
                {
                    try
                    {
                        await run();
                        codes.Enqueue("done");
                    }
                    catch (PortaqorException exception)
                    {
                        codes.Enqueue(exception.Code.ToString());
                    }
                }
            });
        });
        lab.Access.Roles(Ben, "customers", "Boss");
        var instance = lab.Add();
        var strict = await instance.StartJobAsync("strict", new Note(""), Ben);
        await lab.ExecuteAsync("UPDATE portaqor.job SET run_after = now() + interval '1 hour'");
        await instance.StartAsync();
        await lab.WaitForAsync(await instance.StartJobAsync("try", new RowInput(strict), Ada), "succeeded");
        Assert.Equal(["Denied", "Denied", "Denied"], codes);
        Assert.Equal(2L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
    }

    private static T Get<T>(JobInstance instance) where T : notnull => (T)instance.Services.GetService(typeof(T))!;
}
