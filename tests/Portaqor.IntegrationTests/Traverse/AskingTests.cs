using System.Collections.Concurrent;
using System.Net.Http.Json;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary><c>StartOnceAsync</c> and <c>PollAsync</c>: work in other systems that starts at most once, and questions that are asked again.</summary>
public sealed class AskingTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.NewGuid();

    private readonly ConcurrentQueue<string> _seen = new();

    private int Count(string what) => _seen.Count(line => line == what);

    private void Start(PortaqorBuilder p, Func<JobContext, CancellationToken, Task<string>> run) =>
        p.Job<Note, Answer>("ship").WithoutRecord("test").Allow(Rule.SignedIn()).Attempts(3)
            .OnEnded((context, _, _) =>
            {
                _seen.Enqueue($"ended {context.Code ?? "-"} {context.MayHaveStarted("ship")}");
                return Task.CompletedTask;
            })
            .Handle(async (context, _, cancellationToken) => new Answer(await run(context, cancellationToken)));

    private Task<string> ShipAsync(JobContext context, Func<Task<string>> start, Func<Task<string?>> confirm, TimeSpan confirmFor, CancellationToken cancellationToken) =>
        context.StartOnceAsync(
            "ship",
            (_, _) =>
            {
                _seen.Enqueue("start");
                return start();
            },
            (_, _) =>
            {
                _seen.Enqueue("confirm");
                return confirm();
            },
            confirmFor, cancellationToken);

    private async Task<(JobLab Lab, Guid Id)> RunAsync(Func<JobContext, CancellationToken, Task<string>> run, string state)
    {
        var lab = await JobLab.CreateAsync(postgres, p => Start(p, run));
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, ended_types) VALUES (gen_random_uuid(), 'new', '1.1.2', '{Worker}', '{ship}')");
        var instance = await lab.StartAsync();
        var id = await instance.StartJobAsync("ship", new Note("x"), Ada);
        await lab.WaitForAsync(id, state);
        return (lab, id);
    }

    private static Task<List<string>> ResultAsync(JobLab lab, Guid id) => lab.ListAsync("SELECT result->>'text', error_code FROM portaqor.job WHERE id = $1", id);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_resumed_question_does_not_read_unrelated_steps(bool confirm)
    {
        var bytes = 0;
        var atQuestion = 0;
        Task<int?> AnswerAsync()
        {
            atQuestion = Volatile.Read(ref bytes);
            return Task.FromResult<int?>(7);
        }

        await using var lab = await JobLab.CreateAsync(postgres, p => Start(p, async (context, stop) =>
        {
            var value = confirm
                ? await context.StartOnceAsync<int>("ship", (_, _) => throw new InvalidOperationException(), (_, _) => AnswerAsync(), TimeSpan.FromMinutes(1), stop)
                : await context.PollAsync("ship", _ => AnswerAsync(), Backoff.Every(TimeSpan.FromSeconds(1)), TimeSpan.FromMinutes(1), stop);
            // After the question the rest of the step results must still be there.
            return $"{value} {await context.StepAsync<int>("count", (_, _) => throw new InvalidOperationException(), stop)}";
        }));
        var id = await lab.Add().StartJobAsync("ship", new Note(""), Ada);
        await lab.ExecuteAsync("UPDATE portaqor.job SET attempt = 1 WHERE id = $1", id);
        await lab.ExecuteAsync("""
            INSERT INTO portaqor.job_step (job_id, name, attempt, result, duration_ms)
            SELECT $1, i::text, 1, to_jsonb(repeat('x', 16384)), 1 FROM generate_series(1, 128) i
            UNION ALL SELECT $1, $2, 1, 'true'::jsonb, 1
            UNION ALL SELECT $1, 'count', 1, '128'::jsonb, 1
            """, id, confirm ? "ship/started" : "ship/since");
        await using var counter = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port)
        {
            ChangeAnswers = answer => Interlocked.Add(ref bytes, answer.Length),
        };
        await lab.StartAsync(new JobInstanceOptions { Port = counter.Port });
        await lab.WaitForAsync(id, "succeeded");
        Assert.Equal(["7 128 -"], await ResultAsync(lab, id));
        TestContext.Current.TestOutputHelper!.WriteLine($"PostgreSQL sent {atQuestion} bytes before the question.");
        Assert.InRange(atQuestion, 1, 256 * 1024);
    }

    [Theory]
    [InlineData(false, "S-1", 2)]
    [InlineData(true, "outcome_unknown", 1)]
    public async Task Confirmation_has_its_own_durable_deadline_after_a_lost_worker(bool alreadyConfirming, string expected, int probes)
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => Start(p, async (context, stop) =>
        {
            try
            {
                return await ShipAsync(context, () => throw new InvalidOperationException("Already started."),
                    () => Task.FromResult(Count("confirm") < 2 ? null : "S-1"), TimeSpan.FromSeconds(5), stop);
            }
            catch (PermanentJobException exception)
            {
                return exception.Code ?? "no specific code";
            }
        }));
        var id = await lab.Add().StartJobAsync("ship", new Note(""), Ada);
        await lab.ExecuteAsync("UPDATE portaqor.job SET attempt = $2 WHERE id = $1", id, alreadyConfirming ? 2 : 1);
        await lab.ExecuteAsync("""
            INSERT INTO portaqor.job_step (job_id, name, attempt, result, duration_ms, finished_at)
            VALUES ($1, 'ship/started', 1, 'true', 1, now() - interval '65 seconds')
            """, id);
        if (alreadyConfirming)
            await lab.ExecuteAsync("""
                INSERT INTO portaqor.job_step (job_id, name, attempt, result, duration_ms, finished_at)
                VALUES ($1, 'ship/confirming', 2, 'true', 1, now() - interval '10 seconds')
                """, id);
        await lab.StartAsync();
        await lab.WaitForAsync(id, "succeeded");
        Assert.Equal([$"{expected} -"], await ResultAsync(lab, id));
        Assert.Equal((0, probes), (Count("start"), Count("confirm")));
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_step WHERE job_id = $1 AND name = 'ship/confirming'", id));
    }

    [Fact]
    public async Task A_hundred_questions_keep_one_summary_and_no_synthetic_inputs()
    {
        var calls = 0;
        await using var lab = await JobLab.CreateAsync(postgres, p => Start(p, async (context, stop) => $"{await context.PollAsync(
            "shipped", _ => Task.FromResult<int?>(++calls == 100 ? 7 : null), Backoff.Every(TimeSpan.FromMilliseconds(100)), TimeSpan.FromMinutes(2), stop)}"));
        var worker = await lab.StartAsync(new JobInstanceOptions { Times = JobLab.Short with { PollEvery = TimeSpan.FromMilliseconds(50) } });
        var id = await worker.StartJobAsync("ship", new Note("x"), Ada);

        await lab.WaitForAsync(id, "succeeded", TimeSpan.FromSeconds(60));
        Assert.Equal(["7 -"], await ResultAsync(lab, id));
        Assert.Equal(100, calls);
        Assert.Equal(["started", "delayed", "started", "succeeded"], await lab.TimelineAsync(id));
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_input WHERE job_id = $1", id));
    }

    [Fact]
    public async Task Work_that_answers_starts_once_also_when_the_handler_runs_again()
    {
        var (lab, id) = await RunAsync(async (context, stop) =>
        {
            var shipment = await ShipAsync(context, () => Task.FromResult("S-1"), () => Task.FromResult<string?>("wrong"), TimeSpan.FromSeconds(5), stop);
            await context.DelayAsync(TimeSpan.FromSeconds(0.1), stop);
            return shipment;
        }, "succeeded");
        await using var _ = lab;

        Assert.Equal(["S-1 -"], await ResultAsync(lab, id));
        Assert.Equal((1, 0), (Count("start"), Count("confirm")));
    }

    [Fact]
    public async Task A_lost_answer_is_confirmed_and_the_work_is_not_started_again()
    {
        var (lab, id) = await RunAsync(
            (context, stop) => ShipAsync(context, () => throw new TimeoutException("No answer."), () => Task.FromResult(Count("confirm") < 2 ? null : "S-1"), TimeSpan.FromSeconds(30), stop),
            "succeeded");
        await using var _ = lab;

        Assert.Equal(["S-1 -"], await ResultAsync(lab, id));
        Assert.Equal((1, 2), (Count("start"), Count("confirm")));
        // The pause between the questions held no worker.
        Assert.Contains("delayed", await lab.TimelineAsync(id));
    }

    [Fact]
    public async Task Work_that_nobody_finds_ends_the_job_with_an_unknown_outcome()
    {
        var (lab, id) = await RunAsync(
            (context, stop) => ShipAsync(context, () => throw new TimeoutException("No answer."), () => Task.FromResult<string?>(null), TimeSpan.FromSeconds(1.5), stop), "failed");
        await using var _ = lab;

        Assert.Equal(["- outcome_unknown"], await ResultAsync(lab, id));
        Assert.Equal(1, Count("start"));
        Assert.InRange(Count("confirm"), 2, 4);
        await Eventually.TrueAsync(() => _seen.Contains("ended outcome_unknown True"), what: "the work after the end");
    }

    [Fact]
    public async Task A_failure_that_surely_came_before_the_start_may_start_again()
    {
        var (lab, id) = await RunAsync(
            (context, stop) => ShipAsync(
                context,
                () => Count("start") < 3 ? throw new PortaqorException(ErrorCode.Unavailable, "Full.") { NothingHappened = true, RetryAfter = TimeSpan.FromSeconds(0.2) } : Task.FromResult("S-1"),
                () => Task.FromResult<string?>("wrong"), TimeSpan.FromSeconds(5), stop),
            "succeeded");
        await using var _ = lab;

        Assert.Equal(["S-1 -"], await ResultAsync(lab, id));
        Assert.Equal((3, 0), (Count("start"), Count("confirm")));
    }

    [Fact]
    public async Task An_outage_during_the_confirmation_is_no_answer_so_the_job_comes_back()
    {
        var (lab, id) = await RunAsync(
            (context, stop) => ShipAsync(
                context, () => throw new TimeoutException("No answer."),
                () => Count("confirm") < 3 ? throw new PortaqorException(ErrorCode.Unavailable, "Down.") { RetryAfter = TimeSpan.FromSeconds(0.6) } : Task.FromResult<string?>("S-1"), TimeSpan.FromSeconds(1), stop),
            "succeeded");
        await using var _ = lab;

        Assert.Equal(["S-1 -"], await ResultAsync(lab, id));
        Assert.Equal((1, 3), (Count("start"), Count("confirm")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Portaqor_knows_whether_a_service_request_has_left(bool arrives)
    {
        await using var service = await FakeService.StartAsync();
        // Nobody listens on the closed port, so the request cannot have arrived. The other service takes the request and drops the connection.
        var closed = new Uri($"http://127.0.0.1:{FreePort.Next()}/");
        if (arrives) service.Script.Always(Reply.Drop(), request => request.Address == "/ships");
        await using var lab = await JobLab.CreateAsync(postgres, p => Start(p.Service("erp", ServiceSignIn.None()), (context, stop) => ShipAsync(
            context,
            async () =>
            {
                using var answer = await context.Service("erp").PostAsJsonAsync("ships", new { order = 1 }, stop);
                return "S-1";
            },
            () => Task.FromResult<string?>("found"), TimeSpan.FromSeconds(1), stop)));
        var instance = await lab.StartAsync(new JobInstanceOptions
        {
            Settings = new Dictionary<string, string?> { ["Portaqor:Services:erp:Url"] = (arrives ? service.Url : closed).AbsoluteUri, ["Portaqor:Services:erp:AllowedNetworks:0"] = "127.0.0.0/8" },
        });
        var id = await instance.StartJobAsync("ship", new Note("x"), Ada);

        if (arrives)
        {
            await lab.WaitForAsync(id, "succeeded");
            Assert.Equal(["found -"], await ResultAsync(lab, id));
            Assert.Equal(1, Count("start"));
            return;
        }

        await Eventually.TrueAsync(async () => (await lab.TimelineAsync(id)).Contains("given_back"), what: "the outage");
        Assert.Equal(0, Count("confirm"));
        Assert.Empty(await lab.ListAsync("SELECT name FROM portaqor.job_step WHERE job_id = $1", id));
    }

    [Fact]
    public async Task A_question_is_asked_until_there_is_an_answer_and_long_pauses_hold_no_worker()
    {
        var (lab, id) = await RunAsync(async (context, stop) =>
        {
            var answer = await context.PollAsync(
                "shipped",
                _ =>
                {
                    _seen.Enqueue("ask");
                    return Task.FromResult<int?>(Count("ask") < 4 ? null : 7);
                },
                Backoff.From(TimeSpan.FromSeconds(0.2), max: TimeSpan.FromSeconds(1)), TimeSpan.FromMinutes(1), stop);
            return $"{answer}";
        }, "succeeded");
        await using var _ = lab;

        Assert.Equal(["7 -"], await ResultAsync(lab, id));
        Assert.Equal(4, Count("ask"));
        Assert.Contains("delayed", await lab.TimelineAsync(id));
        Assert.Equal(0, await lab.ScalarAsync<int>("SELECT failures FROM portaqor.job WHERE id = $1", id));
    }

    [Fact]
    public async Task The_deadline_counts_from_the_first_question_also_after_a_failed_attempt_and_no_answer_stays_no_answer()
    {
        // Started by the first question, so that the start of the database and the host does not count.
        var clock = new System.Diagnostics.Stopwatch();
        var (lab, id) = await RunAsync(async (context, stop) =>
        {
            var answer = await context.PollAsync(
                "shipped",
                _ =>
                {
                    clock.Start();
                    _seen.Enqueue("ask");
                    if (Count("ask") == 2) throw new PortaqorException(ErrorCode.Conflict, "A failed attempt.") { RetryAfter = TimeSpan.FromSeconds(1) };
                    if (Count("ask") == 3) throw new PortaqorException(ErrorCode.Unavailable, "Counts as no answer yet.");
                    return Task.FromResult<string?>(null);
                },
                Backoff.Every(TimeSpan.FromSeconds(0.3)), TimeSpan.FromSeconds(3), stop);
            _seen.Enqueue(answer ?? "none");
            var asked = Count("ask");
            // The handler runs again from the top. The answer must be the same, although the time is over now.
            await context.DelayAsync(TimeSpan.FromSeconds(0.1), stop);
            return $"{answer ?? "none"}";
        }, "succeeded");
        await using var _ = lab;

        Assert.Equal(["none -"], await ResultAsync(lab, id));
        Assert.Equal(2, Count("none"));
        // Three seconds, and not three more after the failure in the middle.
        Assert.InRange(clock.Elapsed.TotalSeconds, 3, 6.5);
        Assert.Equal(1, await lab.ScalarAsync<int>("SELECT failures FROM portaqor.job WHERE id = $1", id));
    }

    [Theory]
    [InlineData(0.2)]
    [InlineData(60)]
    public async Task A_cancel_ends_the_questions_at_once(double pause)
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => Start(p, async (context, stop) => $"{await context.PollAsync(
            "shipped",
            _ =>
            {
                _seen.Enqueue("ask");
                return Task.FromResult<string?>(null);
            },
            Backoff.Every(TimeSpan.FromSeconds(pause)), TimeSpan.FromHours(1), stop)}"));
        var instance = await lab.StartAsync();
        var id = await instance.StartJobAsync("ship", new Note("x"), Ada);
        await Eventually.TrueAsync(() => Count("ask") > 0, what: "the first question");

        await instance.Call(Ada).Jobs.CancelAsync(id, JobLab.Token);

        await lab.WaitForAsync(id, "cancelled", TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Names_are_unique_and_neither_runs_inside_a_step()
    {
        var (lab, id) = await RunAsync(async (context, stop) =>
        {
            await context.StepAsync("a", (_, _) => Task.CompletedTask, stop);
            var twice = await Record.ExceptionAsync(() => context.StartOnceAsync("a", (_, _) => Task.FromResult(1), (_, _) => Task.FromResult<int?>(1), TimeSpan.Zero, stop));
            Exception? started = null, asked = null;
            await context.StepAsync("b", async (_, _) =>
            {
                started = await Record.ExceptionAsync(() => context.StartOnceAsync("c", (_, _) => Task.FromResult(1), (_, _) => Task.FromResult<int?>(1), TimeSpan.Zero, stop));
                asked = await Record.ExceptionAsync(() => context.PollAsync("d", _ => Task.FromResult<int?>(1), Backoff.Every(TimeSpan.FromSeconds(1)), TimeSpan.FromSeconds(1), stop));
            }, stop);
            return $"{twice?.GetType().Name} {started?.GetType().Name} {asked?.GetType().Name}";
        }, "succeeded");
        await using var _ = lab;

        Assert.Equal(["InvalidOperationException InvalidOperationException InvalidOperationException -"], await ResultAsync(lab, id));
    }
}
