using System.Collections.Concurrent;
using System.Diagnostics;
using Npgsql;
using Portaqor.Calls;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>What a handler reaches through its context: steps, inputs and progress.</summary>
public sealed class ContextTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.NewGuid();

    private static Task<int> HurryAsync(JobLab lab) => lab.ExecuteAsync("UPDATE portaqor.job SET run_after = now() - interval '5 seconds' WHERE state = 'queued'");

    [Fact]
    public async Task A_finished_step_runs_once_and_its_key_never_changes()
    {
        var steps = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("steps").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go")
            .Handle(async (c, _, cancellationToken) =>
            {
                var first = await c.StepAsync("first", (step, _) =>
                {
                    steps.Enqueue($"first {step.IdempotencyKey}");
                    return Task.FromResult(new Answer("kept", 41));
                }, cancellationToken);
                await c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), cancellationToken);
                var second = await c.StepAsync("second", (step, _) =>
                {
                    steps.Enqueue($"second {step.IdempotencyKey}");
                    return steps.Count(entry => entry.StartsWith("second", StringComparison.Ordinal)) % 2 == 1 ? throw new InvalidOperationException("The effect happened, the step did not end.") : Task.FromResult(1);
                }, cancellationToken);
                // A step without a result.
                await c.StepAsync("third", (_, _) => Task.CompletedTask, cancellationToken);
                return new Answer(first.Text, first.Number + second);
            }));
        var instance = await lab.StartAsync();
        var jobs = new[] { await instance.StartJobAsync("steps", new Note("a"), Ada) };
        await lab.WaitForAsync(jobs[0], "waiting");
        await instance.Call(Ada).Jobs.SendInputAsync(jobs[0], "go", new Note(""), JobLab.Token);
        await Eventually.PassesAsync(async () =>
        {
            await HurryAsync(lab);
            Assert.Equal("succeeded", await lab.StateAsync(jobs[0]));
        });

        Assert.Equal([$"first {jobs[0]:D}/first", $"second {jobs[0]:D}/second", $"second {jobs[0]:D}/second"], steps);
        Assert.Equal("42", await lab.ScalarAsync<string>("SELECT result->>'number' FROM portaqor.job WHERE id = $1", jobs[0]));
        Assert.Equal(["first 1", "second 3", "third 3"], await lab.ListAsync("SELECT name, attempt FROM portaqor.job_step WHERE job_id = $1 ORDER BY finished_at", jobs[0]));
    }

    [Fact]
    public async Task The_time_of_the_start_stays_the_same_in_every_attempt()
    {
        var seen = new ConcurrentQueue<(int Attempt, DateTimeOffset CreatedAt)>();
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, None>("times").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go")
            .Handle(async (c, _, cancellationToken) =>
            {
                seen.Enqueue((c.Attempt, c.CreatedAt));
                await c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), cancellationToken);
                return seen.Count < 3 ? throw new InvalidOperationException("Once more.") : None.Value;
            }));
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("times", new Note("a"), Ada);
        await lab.WaitForAsync(job, "waiting");
        await lab.ExecuteAsync("UPDATE portaqor.job SET created_at = '2026-01-02 03:04:05.678Z' WHERE id = $1", job);
        await instance.Call(Ada).Jobs.SendInputAsync(job, "go", new Note(""), JobLab.Token);
        await Eventually.PassesAsync(async () =>
        {
            await HurryAsync(lab);
            Assert.Equal("succeeded", await lab.StateAsync(job));
        });

        Assert.Equal(3, seen.Select(entry => entry.Attempt).Distinct().Count());
        Assert.InRange(DateTimeOffset.UtcNow - seen.First().CreatedAt, TimeSpan.FromMinutes(-1), TimeSpan.FromMinutes(2));
        Assert.All(seen.Skip(1), entry => Assert.Equal(DateTimeOffset.Parse("2026-01-02T03:04:05.678Z", System.Globalization.CultureInfo.InvariantCulture), entry.CreatedAt));
    }

    [Fact]
    public async Task Mistakes_with_steps_are_reported()
    {
        var errors = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("steps").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go")
            .Handle(async (c, _, cancellationToken) =>
            {
                await c.StepAsync("a", (_, _) => Task.FromResult(1), cancellationToken);
                await TryAsync(() => c.StepAsync("a", (_, _) => Task.FromResult(2), cancellationToken));
                await TryAsync(() => c.StepAsync("large", (_, _) => Task.FromResult(new string('x', 70_000)), cancellationToken));
                await TryAsync(() => c.StepAsync("wait", (_, _) => c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), cancellationToken), cancellationToken));
                await TryAsync(() => c.WaitForAsync<Note>("unknown", TimeSpan.FromMinutes(1), cancellationToken));
                await TryAsync(() => c.WaitForAsync<Answer>("go", TimeSpan.FromMinutes(1), cancellationToken));
                await TryAsync(() => c.ReportAsync(new JobProgress(50, Data: new string('x', 5000)), cancellationToken));
                await TryAsync(() => c.ReportAsync(new JobProgress(101), cancellationToken));
                return new Answer("");

                async Task TryAsync(Func<Task> run)
                {
                    try
                    {
                        await run();
                        errors.Enqueue("no error");
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
                    {
                        errors.Enqueue(exception.Message);
                    }
                }
            }));
        var instance = await lab.StartAsync();
        await lab.WaitForAsync(await instance.StartJobAsync("steps", new Note(""), Ada), "succeeded");
        Assert.Collection(errors,
            text => Assert.Contains("used twice", text, StringComparison.Ordinal),
            text => Assert.Contains("At most 65536", text, StringComparison.Ordinal),
            text => Assert.Contains("outside a step", text, StringComparison.Ordinal),
            text => Assert.Contains("registers no input 'unknown'", text, StringComparison.Ordinal),
            text => Assert.Contains("registered as Note", text, StringComparison.Ordinal),
            text => Assert.Contains("At most 4096", text, StringComparison.Ordinal),
            text => Assert.Contains("100", text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Inputs_that_arrive_early_are_used_once_and_in_order()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("two").WithoutRecord("test").Allow(Rule.SignedIn())
            .Input<Note>("go").Input<Note>("vote", Rule.Any(Rule.Owner(), Rule.Roles("Approver")))
            .Handle(async (c, _, cancellationToken) =>
            {
                await c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), cancellationToken);
                var first = await c.WaitForAsync<Note>("vote", TimeSpan.FromMinutes(1), cancellationToken);
                var second = await c.WaitForAsync<Note>("vote", TimeSpan.FromMinutes(1), cancellationToken);
                var third = await c.WaitForAsync<Note>("vote", TimeSpan.FromMinutes(1), cancellationToken);
                return new Answer($"{first.Value.Text}{second.Value.Text}{third.Value.Text} {second.From.ContactId}");
            }));
        var eve = Guid.NewGuid();
        lab.Access.Roles(eve, "customers", "Approver");
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("two", new Note(""), Ada);
        await lab.WaitForAsync(job, "waiting");
        await instance.Call(Ada).Jobs.SendInputAsync(job, "vote", new Note("1"), JobLab.Token);
        await instance.Call(eve).Jobs.SendInputAsync(job, "vote", new Note("2"), JobLab.Token);
        // It waits for another input, so these two do not wake it.
        Assert.Equal("waiting", await lab.StateAsync(job));
        await instance.Call(Ada).Jobs.SendInputAsync(job, "go", new Note(""), JobLab.Token);
        await Eventually.PassesAsync(async () => Assert.Equal(["waiting vote"], await lab.ListAsync("SELECT state, wait_name FROM portaqor.job WHERE id = $1", job)));
        await instance.Call(Ada).Jobs.SendInputAsync(job, "vote", new Note("3"), JobLab.Token);
        await lab.WaitForAsync(job, "succeeded");

        Assert.Equal($"123 {eve}", await lab.ScalarAsync<string>("SELECT result->>'text' FROM portaqor.job WHERE id = $1", job));
        Assert.Equal(["go#1", "vote#1", "vote#2", "vote#3"], await lab.ListAsync("SELECT used_by FROM portaqor.job_input WHERE job_id = $1 ORDER BY used_by", job));
        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => instance.Call(Ada).Jobs.SendInputAsync(job, "vote", new Note("4"), JobLab.Token))).Code);
    }

    [Fact]
    public async Task An_input_at_the_moment_of_the_wait_is_not_lost()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("wait").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go")
            .Handle(async (c, _, cancellationToken) => new Answer((await c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), cancellationToken)).Value.Text)));
        var instance = await lab.StartAsync(new JobInstanceOptions { Workers = 20 });
        await Task.WhenAll(Enumerable.Range(0, 200).Select(async number =>
        {
            var contact = Guid.NewGuid();
            var job = await instance.StartJobAsync("wait", new Note(""), contact);
            await Task.Delay(number % 25, JobLab.Token);
            await instance.Call(contact).Jobs.SendInputAsync(job, "go", new Note($"{number}"), JobLab.Token);
        }));
        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded 200"], await lab.ListAsync("SELECT state, count(*) FROM portaqor.job GROUP BY 1")));
        Assert.Equal(200L, await lab.ScalarAsync<long>("SELECT count(DISTINCT result->>'text') FROM portaqor.job"));
    }

    [Fact]
    public async Task An_input_and_a_wait_that_are_stored_at_the_same_moment_see_each_other()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("wait").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go").Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var instance = lab.Add();
        var worker = Guid.NewGuid();
        var from = new Originator(OriginatorKind.Contact, Ada);

        // The job is about to wait, and the page sends its input before that is stored.
        var job = await RunningAsync();
        await using (var connection = await lab.Source.OpenConnectionAsync(JobLab.Token))
        {
            await using var transaction = await connection.BeginTransactionAsync(JobLab.Token);
            await ExecuteAsync(connection, "SELECT 1 FROM portaqor.job WHERE id = $1 FOR NO KEY UPDATE", DbValue.Of(job));
            await ExecuteAsync(connection, JobSql.Wait, DbValue.Of(job), DbValue.Of("go"), DbValue.Of("go#1"), DbValue.Of(TimeSpan.FromMinutes(1)), DbValue.Of(1), DbValue.Of(false), DbValue.Of(false));
            var sending = CommitAsync(null, work => JobControl.AddInput(work, job, "go", "{}"u8.ToArray(), from));
            await Task.Delay(300, JobLab.Token);
            Assert.False(sending.IsCompleted);
            await transaction.CommitAsync(JobLab.Token);
            await sending;
        }

        Assert.Equal("queued", await lab.StateAsync(job));

        // The other way round: the input is on its way when the job wants to wait. It then need not.
        job = await RunningAsync();
        await using (var connection = await lab.Source.OpenConnectionAsync(JobLab.Token))
        {
            await using var transaction = await connection.BeginTransactionAsync(JobLab.Token);
            await ExecuteAsync(connection, JobSql.UnfinishedGuard, DbValue.Of(job));
            await ExecuteAsync(connection, JobSql.InputInsert, DbValue.Of(job), DbValue.Of("go"), DbValue.Json("{}"u8.ToArray()), DbValue.Of("contact"), DbValue.Of(Ada), DbValue.Of((string?)null), DbValue.Of(Guid.NewGuid()));
            await ExecuteAsync(connection, JobSql.InputWake, DbValue.Of(job), DbValue.Of("go"));
            var waiting = CommitAsync(new JobLease(job, 1, worker), work =>
            {
                work.Add(WorkPhase.Write, JobSql.WaitTake, [DbValue.Of(job), DbValue.Of("go"), DbValue.Of("go#1")]);
                work.Add(WorkPhase.Write, JobSql.Wait, [DbValue.Of(job), DbValue.Of("go"), DbValue.Of("go#1"), DbValue.Of(TimeSpan.FromMinutes(1)), DbValue.Of(1), DbValue.Of(false), DbValue.Of(false)]);
            });
            await Task.Delay(300, JobLab.Token);
            Assert.False(waiting.IsCompleted);
            await transaction.CommitAsync(JobLab.Token);
            await waiting;
        }

        Assert.Equal("running", await lab.StateAsync(job));
        Assert.Equal(["go#1"], await lab.ListAsync("SELECT used_by FROM portaqor.job_input WHERE job_id = $1", job));

        async Task<Guid> RunningAsync()
        {
            var id = await instance.StartJobAsync("wait", new Note(""), Ada);
            await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'running', attempt = 1, worker_id = $2, lease_until = now() + interval '1 minute' WHERE id = $1", id, worker);
            return id;
        }

        async Task CommitAsync(JobLease? lease, Action<UnitOfWork> add)
        {
            var work = instance.Units.Begin(lease);
            add(work);
            await work.CommitAsync(JobLab.Token);
        }

        static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params NpgsqlParameter[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddRange(parameters);
            await command.ExecuteNonQueryAsync(JobLab.Token);
        }
    }

    [Fact]
    public async Task Waits_outages_throttling_and_shutdowns_are_no_failures()
    {
        const int Each = 6;
        var (waits, unavailable, throttled, stops) = (0, 0, 0, 0);
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("patient").WithoutRecord("test").Allow(Rule.SignedIn()).Attempts(1).Input<Note>("go").Handle(async (c, _, cancellationToken) =>
        {
            for (var number = 0; number < Each; number++)
            {
                await c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), cancellationToken);
                waits = Math.Max(waits, number + 1);
            }

            if (unavailable < Each && ++unavailable <= Each) throw new PortaqorException(ErrorCode.Unavailable, "The service is away.");
            if (throttled < Each && ++throttled <= Each) throw new PortaqorException(ErrorCode.Unavailable, "Too many requests.") { RetryAfter = TimeSpan.FromMinutes(2) };
            if (stops < Each)
            {
                stops++;
                await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
            }

            return new Answer("");
        }));
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("patient", new Note(""), Ada);
        for (var number = 0; number < Each; number++)
        {
            await Eventually.PassesAsync(async () => Assert.Equal((number + 1L, "waiting"), (await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_timeline WHERE kind = 'waiting'"), await lab.StateAsync(job))));
            await instance.Call(Ada).Jobs.SendInputAsync(job, "go", new Note(""), JobLab.Token);
        }

        for (var number = 0; number < Each; number++)
        {
            await Eventually.PassesAsync(async () =>
            {
                await HurryAsync(lab);
                Assert.Equal(number + 1, stops);
            });
            await instance.StopAsync();
            instance = await lab.StartAsync();
        }

        await lab.WaitForAsync(job, "succeeded");
        Assert.Equal((Each, Each, Each, Each), (waits, unavailable, throttled, stops));
        Assert.Equal(0, await lab.ScalarAsync<int>("SELECT failures::int FROM portaqor.job"));
        // A claim that is on its way at a stop can bring the job once more. It is given back before its handler starts, as the numbers above show.
        const int Handled = (4 * Each) + 1;
        Assert.InRange(await lab.ScalarAsync<int>("SELECT attempt::int FROM portaqor.job"), Handled, Handled + Each);
    }

    [Fact]
    public async Task A_missed_deadline_ends_the_job()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("late").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go")
            .Handle(async (c, _, cancellationToken) => new Answer((await c.WaitForAsync<Note>("go", TimeSpan.FromSeconds(1), cancellationToken)).Value.Text)));
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("late", new Note(""), Ada);
        await lab.WaitForAsync(job, "failed");
        Assert.Equal("input_deadline", await lab.ScalarAsync<string>("SELECT error_code FROM portaqor.job WHERE id = $1", job));
        Assert.Equal(["started", "waiting", "failed"], await lab.TimelineAsync(job));
        // No attempt was there to write the entry for the end.
        await Eventually.PassesAsync(async () => Assert.Equal(["job late failed"], await lab.ListAsync("SELECT operation, outcome FROM portaqor.audit_entry WHERE job_id = $1", job)));
    }

    [Fact]
    public async Task Waiting_jobs_need_no_worker()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.Job<Note, Answer>("wait").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go")
                .Handle(async (c, _, cancellationToken) => new Answer((await c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), cancellationToken)).Value.Text));
            p.Job<Note, Answer>("quick").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(new Answer("")));
        });
        var instance = await lab.StartAsync(new JobInstanceOptions { Workers = 2 });
        for (var index = 0; index < 100; index++) await instance.StartJobAsync("wait", new Note(""), Guid.NewGuid());
        await Eventually.PassesAsync(async () => Assert.Equal(100L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'waiting'")), TimeSpan.FromSeconds(30));
        var watch = Stopwatch.StartNew();
        await lab.WaitForAsync(await instance.StartJobAsync("quick", new Note(""), Ada), "succeeded");
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Reading_early_inputs_does_not_bypass_the_progress_interval()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("counts").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go")
            .Handle(async (c, _, token) =>
            {
                for (var number = 1; number <= 6; number++)
                {
                    await c.ReportAsync(new JobProgress(number, $"row {number}"), token);
                    await c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), token);
                }

                return new Answer("");
            }));
        var instance = lab.Add(new JobInstanceOptions { Times = JobLab.Short with { ReportEvery = TimeSpan.FromMinutes(1) } });
        var job = await instance.StartJobAsync("counts", new Note(""), Ada);
        for (var index = 0; index < 5; index++) await instance.Call(Ada).Jobs.SendInputAsync(job, "go", new Note(""), JobLab.Token);
        await instance.StartAsync();
        await lab.WaitForAsync(job, "waiting");
        Assert.Equal(["6 row 6"], await lab.ListAsync("SELECT percent, step FROM portaqor.job WHERE id = $1", job));
        // Start, claim, at most two progress writes and the wait.
        Assert.InRange(await lab.ScalarAsync<int>("SELECT revision FROM portaqor.job WHERE id = $1", job), 3, 5);
    }

    [Fact]
    public async Task A_progress_label_cannot_end_with_half_a_character()
    {
        var text = new string('a', 499);
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("counts").WithoutRecord("test").Allow(Rule.SignedIn()).Attempts(1)
            .Handle(async (c, _, token) =>
            {
                await c.ReportAsync(new JobProgress(50, text + "\U0001F4C4"), token);
                return new Answer("");
            }));
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("counts", new Note(""), Ada);
        await Eventually.TrueAsync(() => lab.ScalarAsync<bool>("SELECT finished_at IS NOT NULL FROM portaqor.job WHERE id = $1", job));
        Assert.Equal("succeeded", await lab.StateAsync(job));
        Assert.Equal(text, await lab.ScalarAsync<string>("SELECT step FROM portaqor.job WHERE id = $1", job));
    }

    [Fact]
    public async Task A_job_can_name_the_type_of_its_progress_data()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, None>("report").WithoutRecord("test").Allow(Rule.SignedIn()).Progress<Answer>().Attempts(1)
            .Handle(async (context, _, token) =>
            {
                await context.ReportAsync(new JobProgress(10), token);
                await Assert.ThrowsAsync<InvalidOperationException>(() => context.ReportAsync(new JobProgress(20, Data: new Note("wrong")), token));
                await context.ReportAsync(new JobProgress(30, Data: new Answer("done", 42)), token);
                return None.Value;
            }));
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("report", new Note(""), Ada);
        await lab.WaitForAsync(job, "succeeded");
        Assert.Equal("42", await lab.ScalarAsync<string>("SELECT progress->>'number' FROM portaqor.job WHERE id = $1", job));
    }

    [Fact]
    public async Task Progress_is_stored_at_most_once_a_second_and_the_last_value_always()
    {
        var took = TimeSpan.Zero;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("counts").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (c, input, cancellationToken) =>
        {
            var watch = Stopwatch.StartNew();
            for (var number = 1; number <= 1000; number++)
            {
                await c.ReportAsync(new JobProgress(number / 20, $"row {number}", new Answer("", number)), cancellationToken);
                if (number % 10 == 0) await Task.Delay(TimeSpan.FromMilliseconds(15), cancellationToken);
            }

            // The last value arrives also while the handler goes on without another report.
            await Task.Delay(TimeSpan.FromSeconds(input.Text == "stay" ? 3 : 0), cancellationToken);
            took = watch.Elapsed;
            return new Answer("");
        }));
        var instance = await lab.StartAsync();
        var staying = await instance.StartJobAsync("counts", new Note("stay"), Ada);
        await Eventually.PassesAsync(async () => Assert.Equal(["running 50 row 1000 1000"], await lab.ListAsync("SELECT state, percent, step, progress->>'number' FROM portaqor.job WHERE id = $1", staying)));
        await lab.WaitForAsync(staying, "succeeded");
        var ending = await instance.StartJobAsync("counts", new Note(""), Ada);
        await lab.WaitForAsync(ending, "succeeded");
        Assert.Equal(["100 row 1000 1000"], await lab.ListAsync("SELECT percent, step, progress->>'number' FROM portaqor.job WHERE id = $1", ending));
        // Revisions: the start, the claim, the end, the first progress and the last, and between them one for each half second of this test.
        Assert.InRange(await lab.ScalarAsync<int>("SELECT revision FROM portaqor.job WHERE id = $1", ending), 5, 5 + (int)(took / JobLab.Short.ReportEvery));
    }

    [Fact]
    public async Task What_the_handler_does_after_a_wait_is_ignored()
    {
        var after = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("stubborn").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go").Handle(async (c, _, cancellationToken) =>
        {
            try
            {
                await c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), cancellationToken);
            }
            catch (Exception exception)
            {
                after.Enqueue(exception.GetType().Name);
            }

            try
            {
                after.Enqueue(c.Originator.ToString());
            }
            catch (Exception exception)
            {
                after.Enqueue(exception.GetType().Name);
            }

            return new Answer("ignored");
        }));
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("stubborn", new Note(""), Ada);
        await lab.WaitForAsync(job, "waiting");
        await Eventually.TrueAsync(() => after.Count == 2);
        await Task.Delay(300, JobLab.Token);
        Assert.Equal(["JobSuspendedException", "JobSuspendedException"], after);
        Assert.Equal("waiting", await lab.StateAsync(job));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_renewal_during_a_wait_distinguishes_suspension_from_a_lost_lease(bool committed)
    {
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource<JobContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lab = await JobLab.CreateAsync(postgres, p =>
            p.Job<Note, Answer>("wait").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go").RequireAudit().Handle(async (c, _, token) =>
            {
                using var registration = token.Register(() => stopped.TrySetResult(c));
                ended.SetResult(await Record.ExceptionAsync(() => c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), token)));
                return new Answer("ignored");
            }));
        using var release = new ManualResetEventSlim();
        await using var proxy = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port)
        {
            ChangeAnswers = answer =>
            {
                if (committed && answer.IndexOf("waiting"u8) >= 0 && blocked.TrySetResult()) release.Wait(JobLab.Token);
            },
        };
        // In the other case, stop the request before the fence and lose its answer after another worker takes the job.
        if (!committed) proxy.CutAnswerTo(request =>
        {
            if (!request.Contains("UPDATE portaqor.job_input", StringComparison.Ordinal)) return false;
            blocked.SetResult();
            release.Wait(JobLab.Token);
            return true;
        });
        Guid job;
        JobContext context;
        JobInstance worker;
        try
        {
            worker = await lab.StartAsync(new JobInstanceOptions
            {
                Port = proxy.Port,
                Times = JobLab.Short with { Lease = TimeSpan.FromMinutes(1), StopAfter = TimeSpan.FromSeconds(40) },
            });
            job = await worker.StartJobAsync("wait", new Note(""), Ada);
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5), JobLab.Token);
            if (!committed) await lab.ExecuteAsync("UPDATE portaqor.job SET worker_id = gen_random_uuid() WHERE id = $1", job);
            Assert.Equal(committed ? "waiting" : "running", await lab.StateAsync(job));
            // Renewal found no lease. Even before the answer arrives the context must already be closed.
            context = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), JobLab.Token);
            // The worker's grace period ends before PostgreSQL's acknowledgement arrives.
            await Task.Delay(JobLab.Short.Grace * 2, JobLab.Token);
            Assert.Throws<JobLostException>(() => context.Originator);
        }
        finally
        {
            release.Set();
        }

        var expected = committed ? typeof(JobSuspendedException) : typeof(JobLostException);
        Assert.IsType(expected, await ended.Task.WaitAsync(TimeSpan.FromSeconds(5), JobLab.Token));
        await worker.StopAsync();
        Assert.Throws(expected, () => context.Originator);
        var calls = 0;
        await Assert.ThrowsAsync(expected, () => context.StepAsync("late", (_, _) => Task.FromResult(++calls), CancellationToken.None));
        await Assert.ThrowsAsync(expected, () => context.ReportAsync(new JobProgress(80), CancellationToken.None));
        await Assert.ThrowsAsync(expected, () => context.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), CancellationToken.None));
        await Assert.ThrowsAsync(expected, () => context.Jobs.StartAsync("wait", new Note("late"), CancellationToken.None));
        Assert.Equal(0, calls);
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_step"));
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
        Assert.Equal(committed ? ["started", "waiting"] : ["started"], await lab.TimelineAsync(job));
        Assert.Equal(committed ? ["waiting"] : ["-"], await lab.ListAsync("SELECT outcome FROM portaqor.audit_entry WHERE job_id = $1", job));
    }

    [Fact]
    public async Task A_job_that_a_step_starts_exists_exactly_when_the_step_is_stored()
    {
        var starts = 0;
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.Job<Note, Answer>("child").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(new Answer("")));
            p.Job<Note, Answer>("parent").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (c, _, cancellationToken) =>
            {
                await c.StepAsync("start", async (_, token) =>
                {
                    await c.Jobs.StartAsync("child", new Note($"{++starts}"), token);
                    return starts == 1 ? throw new InvalidOperationException("The step fails after the start.") : 0;
                }, cancellationToken);
                return new Answer("");
            });
        });
        var instance = await lab.StartAsync();
        var parent = await instance.StartJobAsync("parent", new Note(""), Ada);
        await Eventually.PassesAsync(async () =>
        {
            await HurryAsync(lab);
            Assert.Equal("succeeded", await lab.StateAsync(parent));
        });
        Assert.Equal(["2"], await lab.ListAsync("SELECT input->>'text' FROM portaqor.job WHERE job_type = 'child'"));
    }

    [Fact]
    public async Task A_job_that_an_operation_starts_exists_only_when_the_operation_succeeds()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("child").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var instance = lab.Add();
        var call = instance.Call(Ada);
        // As the pipeline does it: the unit of work of the operation is around the handler and is forgotten when the handler fails.
        var failed = instance.Units.Begin();
        await Assert.ThrowsAsync<InvalidOperationException>(() => call.InUnitOfWorkAsync<int>(failed, async () =>
        {
            await call.Jobs.StartAsync("child", new Note(""), JobLab.Token);
            throw new InvalidOperationException("The handler fails after the start.");
        }));
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
        Assert.Empty(lab.Signals.Hints);

        var work = instance.Units.Begin();
        var id = await call.InUnitOfWorkAsync(work, () => call.Jobs.StartAsync("child", new Note(""), JobLab.Token));
        Assert.Null(await lab.StateAsync(id));
        await work.CommitAsync(JobLab.Token);
        Assert.Equal("queued", await lab.StateAsync(id));
    }

    [Fact]
    public async Task A_file_of_the_call_goes_to_the_job_and_is_given_up_with_it()
    {
        var names = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("import").WithoutRecord("test").Allow(Rule.SignedIn()).AcceptsFile(1, ".csv").Handle(async (c, _, cancellationToken) =>
        {
            await using var content = await c.File.OpenReadAsync(cancellationToken);
            names.Enqueue($"{c.File.Name} {content.Length}");
            return new Answer("");
        }));
        var instance = await lab.StartAsync();
        var call = instance.Call(Ada);
        await Assert.ThrowsAsync<InvalidOperationException>(() => call.Jobs.StartAsync("import", new Note(""), JobLab.Token));
        var job = await call.Jobs.StartAsync("import", new Note(""), new FakeFile("orders.csv"), JobLab.Token);
        await lab.WaitForAsync(job, "succeeded");
        Assert.Equal(["orders.csv 3"], names);
        Assert.Equal(job, Assert.Single(lab.Files.Attached).Job);
        await Eventually.PassesAsync(() => Assert.Equal(lab.Files.Attached.Single().File, Assert.Single(lab.Files.Released)));

        // A job that is not stored leaves no file behind.
        lab.Access.Inactive[Ada] = true;
        await Assert.ThrowsAsync<PortaqorException>(() => call.Jobs.StartAsync("import", new Note(""), new FakeFile("second.csv"), JobLab.Token));
        Assert.Single(lab.Files.Stored);
    }

    /// <summary>An input that arrives later could not be used, because the handler starts from the top and needs the file.</summary>
    [Fact]
    public async Task A_job_with_a_file_waits_at_most_as_long_as_the_file_is_kept()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("import").WithoutRecord("test").Allow(Rule.SignedIn()).AcceptsFile(1, ".csv")
            .Input<Note>("go", Rule.SignedIn()).Handle(async (c, _, cancellationToken) =>
            {
                await c.WaitForAsync<Note>("go", TimeSpan.FromHours(23), cancellationToken);
                return new Answer("");
            }));
        var job = await lab.Add().Call(Ada).Jobs.StartAsync("import", new Note(""), new FakeFile("orders.csv"), JobLab.Token);
        await lab.ExecuteAsync(
            """
            INSERT INTO portaqor.temporary_file (id, environment, site, owner_key, name, content_type, reserved_bytes, job_id, delete_after)
            SELECT file_id, environment, site, 'test', 'orders.csv', 'text/csv', 3, id, now() + interval '1 hour' FROM portaqor.job WHERE id = $1
            """, job);

        await lab.StartAsync();
        await lab.WaitForAsync(job, "waiting");

        Assert.True(await lab.ScalarAsync<bool>("SELECT j.wait_deadline = f.delete_after FROM portaqor.job j JOIN portaqor.temporary_file f ON f.id = j.file_id WHERE j.id = $1", job));
    }

    [Fact]
    public async Task A_contact_has_at_most_twenty_unfinished_jobs()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("child").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var first = lab.Add();
        var second = lab.Add();
        // As pages do it, on two instances at the same moment.
        var starts = await Task.WhenAll(Enumerable.Range(0, 30).Select(async number =>
        {
            var instance = number % 2 == 0 ? first : second;
            try
            {
                await instance.StartJobAsync("child", new Note(""), instance.Call(Ada), start => start with { CheckLimit = true });
                return null;
            }
            catch (PortaqorException exception)
            {
                return (ErrorCode?)exception.Code;
            }
        }));
        Assert.Equal(20, starts.Count(code => code is null));
        Assert.All(starts.Where(code => code is not null), code => Assert.Equal(ErrorCode.Limited, code));
        // Another contact and the same contact on another site are not concerned.
        await first.StartJobAsync("child", new Note(""), first.Call(Guid.NewGuid()), start => start with { CheckLimit = true });
        await first.StartJobAsync("child", new Note(""), first.Call(Ada, "partners"), start => start with { CheckLimit = true });

        // A handler learns it before it changes anything, also for jobs that are only in its unit of work.
        Assert.Equal(ErrorCode.Limited, (await Assert.ThrowsAsync<PortaqorException>(() => first.Call(Ada).Jobs.StartAsync("child", new Note(""), JobLab.Token))).Code);
        var call = first.Call(Guid.NewGuid());
        var work = first.Units.Begin();
        await call.InUnitOfWorkAsync(work, async () =>
        {
            for (var number = 0; number < 20; number++) await call.Jobs.StartAsync("child", new Note(""), JobLab.Token);
            Assert.Equal(ErrorCode.Limited, (await Assert.ThrowsAsync<PortaqorException>(() => call.Jobs.StartAsync("child", new Note(""), JobLab.Token))).Code);
            return 0;
        });
    }

    [Fact]
    public async Task Visitors_share_a_limit_for_each_site()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("child").WithoutRecord("test").Allow(Rule.Custom<Evaluator>()).StartableByPages()
            .Public(new PublicLimits(64, 30, 10, 10), input => input.Text).Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var instance = lab.Add();
        var limit = instance.Settings.Workers.UnfinishedPublicPerSite;
        for (var number = 0; number < limit; number++) await StartAsync(number);
        Assert.Equal(ErrorCode.Limited, (await Assert.ThrowsAsync<PortaqorException>(() => StartAsync(limit))).Code);
        // Signed-in contacts still get theirs.
        await instance.StartJobAsync("child", new Note(""), instance.Call(Ada), start => start with { CheckLimit = true });

        Task<Guid> StartAsync(int number) => instance.StartJobAsync("child", new Note(""), instance.Call(key: BitConverter.GetBytes(number)), start => start with { CheckLimit = true });
    }

    [Fact]
    public async Task An_event_starts_its_job_once()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("child").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var instance = lab.Add();
        byte[] key = [1, 2, 3];
        var first = await StartAsync();
        var second = await StartAsync();
        Assert.Equal("queued", await lab.StateAsync(first));
        Assert.Null(await lab.StateAsync(second));

        async Task<Guid> StartAsync()
        {
            var start = JobStart.For(instance.Call(Ada), instance.Registrations.Jobs["child"], new Note("")) with { EventKeyHash = key };
            var work = instance.Units.Begin();
            work.Add(WorkPhase.Write, """
                INSERT INTO portaqor.incoming_event (key_hash, environment, site, caller, event, event_id, job_id, reference)
                VALUES ($1, 'main', 'customers', 'billing', 'paid', 'evt-1', $2, 'X') ON CONFLICT (key_hash) DO NOTHING
                """, [DbValue.Bytes(key), DbValue.Of(start.Id)]);
            ((IJobStarter)instance.Services.GetService(typeof(IJobStarter))!).Add(work, start);
            await work.CommitAsync(JobLab.Token);
            return start.Id;
        }
    }

    internal sealed class Evaluator : IAccessEvaluator
    {
        public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) => Task.FromResult(AccessAnswer.Allow());
    }
}
