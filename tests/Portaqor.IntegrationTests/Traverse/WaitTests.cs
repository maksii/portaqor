using System.Collections.Concurrent;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>Jobs that go on after a deadline or a delay. Waits that fail at the deadline are in <c>CancelAndInputTests</c>.</summary>
public sealed class WaitTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.NewGuid();

    /// <summary>One slot, and one running job for a contact. A waiting job that held either would block everything else.</summary>
    private static readonly JobInstanceOptions OneSlot = new()
    {
        Workers = 1,
        // A lease that ends on a slow computer would add an attempt.
        Times = JobLab.Short with { Lease = TimeSpan.FromMinutes(1), StopAfter = TimeSpan.FromSeconds(50) },
        Settings = new Dictionary<string, string?> { ["Portaqor:Workers:RunningPerContact"] = "1" },
    };

    private static JobBuilder<JobContext, Note, Answer> Order(PortaqorBuilder p) =>
        p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("approval").OneAtATime(input => input.Text);

    private static void Other(PortaqorBuilder p) =>
        p.Job<Note, Answer>("other").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, input, _) => Task.FromResult(new Answer(input.Text)));

    /// <summary>Moves the deadline of a waiting job into the past.</summary>
    private static Task<int> ExpireAsync(JobLab lab, Guid job) =>
        lab.ExecuteAsync(
            """
            UPDATE portaqor.job SET wait_continue_at = now() - interval '1 second', wait_deadline = CASE WHEN wait_deadline = 'infinity' THEN wait_deadline ELSE now() - interval '1 second' END
             WHERE id = $1 AND state = 'waiting'
            """,
            job);

    private static Task<string?> ResultAsync(JobLab lab, Guid job) => lab.ScalarAsync<string>("SELECT result->>'text' FROM portaqor.job WHERE id = $1", job);

    [Fact]
    public async Task Without_an_answer_a_job_goes_on_at_the_deadline_and_repeats_no_finished_step()
    {
        var runs = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Other(p);
            Order(p).Handle(async (c, _, stop) =>
            {
                await c.StepAsync("ask", (_, _) => { runs.Enqueue("ask"); return Task.CompletedTask; }, stop);
                await c.ReportAsync(new JobProgress(40, "Waits for the manager"), stop);
                var first = await c.TryWaitForAsync<Note>("approval", TimeSpan.FromDays(3), stop);
                await c.StepAsync("remind", (_, _) => { runs.Enqueue(first is null ? "remind" : "answered"); return Task.CompletedTask; }, stop);
                // An attempt that fails after the deadline. The next one must not wait again.
                if (c.Attempt == 2) throw new PortaqorException(ErrorCode.Unavailable, "As asked.");
                var second = await c.TryWaitForAsync<Note>("approval", TimeSpan.FromDays(3), stop);
                return new Answer($"{first?.Value.Text ?? "nobody"}, {second?.Value.Text ?? "nobody"} {second?.From.ContactId}");
            });
        });
        var instance = await lab.StartAsync(OneSlot);
        var job = await instance.StartJobAsync("order", new Note("chairs"), Ada);
        await lab.WaitForAsync(job, "waiting");
        Assert.Equal(["approval approval#1 40 - True"], await lab.ListAsync(
            "SELECT wait_name, wait_continue, percent, lease_until, wait_continue_at BETWEEN now() + interval '71 hours' AND now() + interval '72 hours' FROM portaqor.job WHERE id = $1", job));
        // Neither a slot nor the limit of the contact is used, and it is still the only job for its key.
        await lab.WaitForAsync(await instance.StartJobAsync("other", new Note(""), Ada), "succeeded");
        Assert.Equal(job, await instance.Call(Ada).Jobs.StartAsync("order", new Note("chairs"), JobLab.Token));

        await ExpireAsync(lab, job);
        await Eventually.PassesAsync(async () => Assert.Equal(["waiting approval#2"], await lab.ListAsync("SELECT state, wait_continue FROM portaqor.job WHERE id = $1", job)));
        Assert.Equal(["ask", "remind"], runs);
        await instance.Call(Ada).Jobs.SendInputAsync(job, "approval", new Note("yes"), JobLab.Token);
        await lab.WaitForAsync(job, "succeeded");

        Assert.Equal($"nobody, yes {Ada}", await ResultAsync(lab, job));
        Assert.Equal(["ask", "remind"], runs);
        Assert.Equal(["started", "waiting", "no_input", "started", "given_back", "started", "waiting", "input", "started", "succeeded"], await lab.TimelineAsync(job));
        Assert.Equal(["0 - - -"], await lab.ListAsync("SELECT failures, error_code, wait_name, wait_deadline FROM portaqor.job WHERE id = $1", job));
        // Every change told the pages that follow the job.
        Assert.Equal(["queued", "waiting"], await lab.ListAsync("SELECT DISTINCT payload->>'state' FROM portaqor.event WHERE subject = $1 AND payload->>'state' IN ('queued', 'waiting') ORDER BY 1", job.ToString()));
        Assert.Equal(await lab.ScalarAsync<int>("SELECT revision - 1 FROM portaqor.job WHERE id = $1", job), (int)await lab.ScalarAsync<long>("SELECT count(DISTINCT revision) FROM portaqor.event WHERE subject = $1 AND revision > 1", job.ToString()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_before_the_deadline_continues_the_job_at_once(bool isEarly)
    {
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lab = await JobLab.CreateAsync(postgres, p => Order(p).Handle(async (c, _, stop) =>
        {
            await go.Task.WaitAsync(stop);
            return new Answer((await c.TryWaitForAsync<Note>("approval", TimeSpan.FromHours(1), stop))?.Value.Text ?? "nobody");
        }));
        // Nothing but the hint can wake it in time.
        var instance = await lab.StartAsync(OneSlot with { Times = OneSlot.Times with { PollEvery = TimeSpan.FromMinutes(1), SweepEvery = TimeSpan.FromMinutes(1) } });
        var id = await instance.Call(Ada).Jobs.StartAsync("order", new Note("chairs"), JobLab.Token);
        await lab.WaitForAsync(id, "running");
        if (!isEarly)
        {
            go.SetResult();
            await lab.WaitForAsync(id, "waiting");
        }

        await instance.Call(Ada).Jobs.SendInputAsync(id, "approval", new Note("yes"), JobLab.Token);
        go.TrySetResult();
        await lab.WaitForAsync(id, "succeeded", TimeSpan.FromSeconds(20));
        Assert.Equal("yes", await ResultAsync(lab, id));
        Assert.Equal(isEarly ? ["started", "succeeded"] : ["started", "waiting", "input", "started", "succeeded"], await lab.TimelineAsync(id));
    }

    [Fact]
    public async Task An_answer_after_the_deadline_changes_nothing_that_was_decided_and_serves_the_next_wait()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => Order(p).Handle(async (c, _, stop) =>
        {
            var first = await c.TryWaitForAsync<Note>("approval", TimeSpan.FromHours(1), stop);
            var second = await c.TryWaitForAsync<Note>("approval", TimeSpan.FromHours(1), stop);
            return new Answer($"{first?.Value.Text ?? "nobody"}, {second?.Value.Text ?? "nobody"}");
        }));
        var worker = await lab.StartAsync();
        var job = await worker.StartJobAsync("order", new Note("chairs"), Ada);
        await lab.WaitForAsync(job, "waiting");
        await worker.StopAsync();
        var api = lab.Add();
        await ExpireAsync(lab, job);
        // No worker has seen the deadline yet, and the page need not know.
        await api.Call(Ada).Jobs.SendInputAsync(job, "approval", new Note("late"), JobLab.Token);
        Assert.Equal("waiting", await lab.StateAsync(job));

        await api.StartAsync();
        await lab.WaitForAsync(job, "succeeded");
        Assert.Equal("nobody, late", await ResultAsync(lab, job));
        Assert.Equal(["started", "waiting", "no_input", "started", "succeeded"], await lab.TimelineAsync(job));
        var error = await Assert.ThrowsAsync<PortaqorException>(() => api.Call(Ada).Jobs.SendInputAsync(job, "approval", new Note("too late"), JobLab.Token));
        Assert.Equal(ErrorCode.Conflict, error.Code);
    }

    [Fact]
    public async Task A_delay_holds_no_worker_and_repeats_no_finished_step()
    {
        var runs = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Other(p);
            Order(p).Handle(async (c, _, stop) =>
            {
                for (var round = 1; ; round++)
                {
                    var number = round;
                    if (await c.StepAsync($"look {number}", (_, _) => { runs.Enqueue($"look {number}"); return Task.FromResult(number == 3); }, stop)) return new Answer($"{c.Attempt}");
                    await c.ReportAsync(new JobProgress(number * 10, $"Looks again after round {number}"), stop);
                    await c.DelayAsync(number == 1 ? TimeSpan.FromSeconds(2) : TimeSpan.FromDays(2), stop);
                }
            });
        });
        var instance = await lab.StartAsync(OneSlot);
        var job = await instance.StartJobAsync("order", new Note("chairs"), Ada);
        await Eventually.PassesAsync(async () => Assert.Equal(["queued 20 Looks again after round 2 - 0 True"], await lab.ListAsync(
            "SELECT state, percent, step, lease_until, failures, run_after BETWEEN now() + interval '47 hours' AND now() + interval '48 hours' FROM portaqor.job WHERE id = $1", job)));
        Assert.True(await lab.ScalarAsync<bool>(
            "SELECT max(at) FILTER (WHERE kind = 'started') - min(at) FILTER (WHERE kind = 'delayed') >= interval '1.9 seconds' FROM portaqor.job_timeline WHERE job_id = $1", job));
        await lab.WaitForAsync(await instance.StartJobAsync("other", new Note(""), Ada), "succeeded");
        Assert.Equal(job, await instance.Call(Ada).Jobs.StartAsync("order", new Note("chairs"), JobLab.Token));
        // An input that no wait asked for is no reason to go on earlier.
        await instance.Call(Ada).Jobs.SendInputAsync(job, "approval", new Note("yes"), JobLab.Token);
        await Task.Delay(TimeSpan.FromSeconds(1), JobLab.Token);
        Assert.Equal("queued", await lab.StateAsync(job));
        Assert.Equal(["look 1", "look 2"], runs);

        await lab.ExecuteAsync("UPDATE portaqor.job SET run_after = now() WHERE id = $1", job);
        await lab.WaitForAsync(job, "succeeded");
        Assert.Equal(["started", "delayed", "started", "delayed", "started", "succeeded"], await lab.TimelineAsync(job));
        Assert.Equal("3", await ResultAsync(lab, job));
        Assert.Equal(["look 1", "look 2", "look 3"], runs);
        Assert.Equal(2L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_timeline WHERE job_id = $1 AND kind = 'delayed' AND detail->>'until' IS NOT NULL AND duration_ms IS NOT NULL", job));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_waiting_job_is_cancelled_at_once_and_never_comes_back(bool isDelay)
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => Order(p).Handle(async (c, _, stop) =>
        {
            if (isDelay) await c.DelayAsync(TimeSpan.FromSeconds(3), stop);
            else await c.TryWaitForAsync<Note>("approval", TimeSpan.FromSeconds(3), stop);
            return new Answer("done");
        }));
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("order", new Note("chairs"), Ada);
        await Eventually.PassesAsync(async () => Assert.Equal(isDelay ? "delayed" : "waiting", (await lab.TimelineAsync(job))[^1]));
        await instance.Call(Ada).Jobs.CancelAsync(job, JobLab.Token);
        Assert.Equal("cancelled", await lab.StateAsync(job));
        await Task.Delay(TimeSpan.FromSeconds(4), JobLab.Token);
        Assert.Equal(["started", isDelay ? "delayed" : "waiting", "cancelled"], await lab.TimelineAsync(job));
    }

    /// <summary>The worker neither hears of the cancel before it waits nor, in half of the cases, of its own commit.</summary>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task A_lost_answer_or_an_accepted_cancel_leaves_one_outcome(bool isDelay, bool loseAnswer, bool cancel)
    {
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[]? marker = null;
        await using var lab = await JobLab.CreateAsync(postgres, p => Order(p).Handle(async (c, _, stop) =>
        {
            inside.TrySetResult();
            await go.Task;
            if (c.Attempt == 1 && loseAnswer) marker = System.Text.Encoding.ASCII.GetBytes(cancel ? "cancelled" : isDelay ? "queued" : "waiting");
            if (isDelay) await c.DelayAsync(TimeSpan.FromSeconds(1), stop);
            else await c.TryWaitForAsync<Note>("approval", TimeSpan.FromSeconds(1), stop);
            return new Answer("done");
        }));
        lab.Signals.IsBroken = true;
        CutConnection? connection = null;
        await using var cut = connection = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port)
        {
            ChangeAnswers = answer =>
            {
                if (marker is not { } text || answer.IndexOf(text) < 0) return;
                marker = null;
                connection!.CutAnswers(1);
            },
        };
        var instance = await lab.StartAsync(new JobInstanceOptions
        {
            Port = cut.Port,
            Times = JobLab.Short with { Lease = TimeSpan.FromMinutes(5), RenewEvery = TimeSpan.FromMinutes(1), StopAfter = TimeSpan.FromMinutes(4) },
        });
        var job = await instance.StartJobAsync("order", new Note("chairs"), Ada);
        await inside.Task.WaitAsync(TimeSpan.FromSeconds(30), JobLab.Token);
        if (cancel) await instance.Call(Ada).Jobs.CancelAsync(job, JobLab.Token);
        go.SetResult();

        var end = cancel ? "cancelled" : "succeeded";
        await Eventually.PassesAsync(async () => Assert.Equal([end], await lab.ListAsync("SELECT outcome FROM portaqor.audit_entry WHERE job_id = $1", job)));
        Assert.Null(marker);
        string[] timeline = cancel ? ["started", "cancel_requested", "cancelled"]
            : isDelay ? ["started", "delayed", "started", "succeeded"] : ["started", "waiting", "no_input", "started", "succeeded"];
        Assert.Equal(timeline, await lab.TimelineAsync(job));
    }

    [Fact]
    public async Task A_paused_service_ends_no_wait_until_staff_release_the_job()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => Order(p).Handle(async (c, _, stop) =>
        {
            await c.TryWaitForAsync<Note>("approval", TimeSpan.FromHours(1), stop);
            await c.DelayAsync(TimeSpan.FromMilliseconds(10), stop);
            return new Answer("done");
        }));
        var before = await lab.StartAsync();
        var job = await before.StartJobAsync("order", new Note("chairs"), Ada);
        await lab.WaitForAsync(job, "waiting");
        await before.StopAsync();
        await ExpireAsync(lab, job);
        await lab.StartAsync(new JobInstanceOptions { Settings = new Dictionary<string, string?> { ["Portaqor:Paused"] = "true" } });
        await Task.Delay(TimeSpan.FromSeconds(2.5), JobLab.Token);
        Assert.Equal("waiting", await lab.StateAsync(job));
        await lab.ExecuteAsync("UPDATE portaqor.job SET released = true WHERE id = $1", job);
        await lab.WaitForAsync(job, "succeeded");
    }

    /// <summary>During an upgrade the sweep of 1.1.1 runs too. It fails every job whose deadline has passed.</summary>
    [Fact]
    public async Task An_older_host_does_not_end_a_wait_that_goes_on_without_an_answer()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("approval").Handle(async (c, input, stop) =>
            new Answer((input.Text == "must" ? await c.WaitForAsync<Note>("approval", TimeSpan.FromSeconds(1), stop) : await c.TryWaitForAsync<Note>("approval", TimeSpan.FromSeconds(1), stop))?.Value.Text ?? "nobody")));
        var instance = await lab.StartAsync(OneSlot with { Times = OneSlot.Times with { SweepEvery = TimeSpan.FromMinutes(5) } });
        var (may, must) = (await instance.StartJobAsync("order", new Note("may"), Ada), await instance.StartJobAsync("order", new Note("must"), Ada));
        await lab.WaitForAsync(may, "waiting");
        await lab.WaitForAsync(must, "waiting");
        await Task.Delay(TimeSpan.FromSeconds(1.5), JobLab.Token);

        // The rows that 1.1.1 looks for.
        Assert.Equal([must.ToString()], await lab.ListAsync("SELECT id FROM portaqor.job WHERE state = 'waiting' AND wait_deadline < statement_timestamp()"));
        Assert.Equal(1.0, await lab.ScalarAsync<double>("SELECT round(extract(epoch FROM wait_continue_at - started_at))::float8 FROM portaqor.job WHERE id = $1", may));
        await instance.StopAsync();
        await lab.StartAsync(OneSlot);
        await lab.WaitForAsync(may, "succeeded");
        await lab.WaitForAsync(must, "failed");
    }

    [Fact]
    public async Task What_an_earlier_wait_left_stops_no_other_job()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("approval").Input<Note>("choice").Handle(async (c, _, stop) =>
        {
            var first = await c.TryWaitForAsync<Note>("approval", TimeSpan.FromHours(1), stop);
            var second = await c.TryWaitForAsync<Note>("choice", TimeSpan.FromHours(1), stop);
            return new Answer($"{first?.Value.Text ?? "nobody"} {second?.Value.Text ?? "nobody"}");
        }));
        var instance = await lab.StartAsync(OneSlot);
        var (old, other) = (await instance.StartJobAsync("order", new Note(""), Ada), await instance.StartJobAsync("order", new Note(""), Ada));
        await lab.WaitForAsync(old, "waiting");
        await lab.WaitForAsync(other, "waiting");
        await instance.Call(Ada).Jobs.SendInputAsync(old, "approval", new Note("yes"), JobLab.Token);
        await Eventually.PassesAsync(async () => Assert.Equal(["choice choice#1"], await lab.ListAsync("SELECT wait_name, wait_continue FROM portaqor.job WHERE id = $1", old)));

        // As if the answer had not cleared the column. Both waits end before the next look.
        await lab.ExecuteAsync("UPDATE portaqor.job SET wait_continue = 'approval#1', wait_continue_at = now() - interval '1 second'");

        await Eventually.PassesAsync(async () => Assert.Equal(["choice choice#1", "choice choice#1"], await lab.ListAsync("SELECT wait_name, wait_continue FROM portaqor.job WHERE state = 'waiting'")));
        await lab.ExecuteAsync("UPDATE portaqor.job SET wait_continue_at = now() - interval '1 second'");
        await lab.WaitForAsync(old, "succeeded");
        await lab.WaitForAsync(other, "succeeded");
        Assert.Equal(("yes nobody", "nobody nobody"), (await ResultAsync(lab, old), await ResultAsync(lab, other)));
    }

    [Fact]
    public async Task A_wait_with_a_key_keeps_its_answer_when_another_attempt_skips_the_one_before()
    {
        var ends = new ConcurrentDictionary<int, string>();
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("phases").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("changed").Input<Note>("choice").Handle(async (c, _, stop) =>
        {
            // The mark is not a step of Portaqor, so the next attempt does not come to this wait at all.
            if (!ends.ContainsKey(1)) ends[1] = (await c.WaitForAsync<Note>("changed", TimeSpan.FromHours(1), key: "phase-1", stop)).Value.Text;
            var choice = await c.WaitForAsync<Note>("choice", TimeSpan.FromHours(1), stop);
            if (!ends.ContainsKey(2))
            {
                await c.DelayAsync(TimeSpan.FromMilliseconds(1), key: "before-2", stop);
                ends[2] = "delayed";
            }

            var second = await c.TryWaitForAsync<Note>("changed", TimeSpan.FromHours(1), key: "phase-2", stop);
            // The same key again, and one without a key that does not count the others.
            var again = await c.WaitForAsync<Note>("changed", TimeSpan.FromHours(1), key: "phase-2", stop);
            var third = await c.WaitForAsync<Note>("changed", TimeSpan.FromHours(1), stop);
            return new Answer($"{ends[1]} {choice.Value.Text} {second?.Value.Text} {again.Value.Text} {third.Value.Text}");
        }));
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("phases", new Note(""), Ada);
        foreach (var (wait, input, value) in new[] { (1, "changed", "one"), (2, "choice", "left"), (3, "changed", "two"), (4, "changed", "three") })
        {
            await Eventually.PassesAsync(async () => Assert.Equal(
                [$"waiting {input} {wait}"],
                await lab.ListAsync("SELECT state, wait_name, (SELECT count(*) FROM portaqor.job_timeline WHERE job_id = $1 AND kind = 'waiting') FROM portaqor.job WHERE id = $1", job)));
            await instance.Call(Ada).Jobs.SendInputAsync(job, input, new Note(value), JobLab.Token);
        }

        await lab.WaitForAsync(job, "succeeded");
        Assert.Equal("one left two two three", await ResultAsync(lab, job));
        Assert.Equal(
            ["changed changed@phase-1", "choice choice#1", " @before-2", "changed changed@phase-2", "changed changed#1"],
            await lab.ListAsync("SELECT name, used_by FROM portaqor.job_input WHERE job_id = $1 ORDER BY seq", job));
    }

    [Fact]
    public async Task A_wait_that_cannot_work_is_refused_and_one_that_failed_before_still_fails()
    {
        var problems = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Order(p).Handle(async (c, _, stop) =>
            {
                await ProblemAsync(() => c.StepAsync("inside", (_, token) => c.DelayAsync(TimeSpan.FromHours(1), token), stop));
                await ProblemAsync(() => c.StepAsync("inside", (_, token) => c.TryWaitForAsync<Note>("approval", TimeSpan.FromHours(1), token), stop));
                await ProblemAsync(() => c.DelayAsync(TimeSpan.Zero, stop));
                await ProblemAsync(() => c.TryWaitForAsync<Note>("approval", TimeSpan.Zero, stop));
                await ProblemAsync(() => c.TryWaitForAsync<Note>("unknown", TimeSpan.FromHours(1), stop));
                await ProblemAsync(() => c.TryWaitForAsync<Answer>("approval", TimeSpan.FromHours(1), stop));
                foreach (var key in new[] { null, " ", "a\nb", new string('k', 201) }) await ProblemAsync(() => c.DelayAsync(TimeSpan.FromHours(1), key!, stop));
                await ProblemAsync(() => c.ReleaseFileAsync(stop));
                await c.WaitForAsync<Note>("approval", TimeSpan.FromHours(1), stop);
                return new Answer("");
            });
            p.Job<Note, Answer>("file").WithoutRecord("test").Allow(Rule.SignedIn()).AcceptsFile(1, ".txt").Input<Note>("approval").Handle(async (c, _, stop) =>
            {
                await ProblemAsync(() => c.DelayAsync(TimeSpan.FromHours(25), stop));
                await ProblemAsync(() => c.TryWaitForAsync<Note>("approval", TimeSpan.FromHours(25), stop));
                return new Answer("");
            });
        });
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("order", new Note("chairs"), Ada);
        await lab.WaitForAsync(job, "waiting");
        Assert.Equal(["Wait outside a step.", "Wait outside a step.", "ArgumentOutOfRangeException", "ArgumentOutOfRangeException"], problems.Take(4));
        Assert.EndsWith("does not register AcceptsFile.", problems.Last(), StringComparison.Ordinal);
        Assert.Equal(11, problems.Count);
        await ExpireAsync(lab, job);
        await lab.WaitForAsync(job, "failed");
        Assert.Equal("input_deadline", await lab.ScalarAsync<string>("SELECT error_code FROM portaqor.job WHERE id = $1", job));

        var file = await instance.Call(Ada).Jobs.StartAsync("file", new Note(""), new FakeFile("orders.txt"), JobLab.Token);
        await lab.WaitForAsync(file, "succeeded");
        Assert.All(problems.Skip(11), text => Assert.Contains("which is kept for 1.00:00:00. It cannot wait for 1.01:00:00", text, StringComparison.Ordinal));
        Assert.Equal(13, problems.Count);

        async Task ProblemAsync(Func<Task> run)
        {
            try
            {
                await run();
            }
            catch (ArgumentOutOfRangeException)
            {
                problems.Enqueue(nameof(ArgumentOutOfRangeException));
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
            {
                problems.Enqueue(exception.Message);
            }
        }
    }
}
