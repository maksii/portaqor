using System.Collections.Concurrent;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.PageCalls.PageWorld;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>Operations with <c>Exclusive</c>, beside jobs with the same lock.</summary>
public sealed class ExclusiveCallTests(PostgresFixture postgres)
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _ends = new();
    private int _running;
    private int _most;
    private int _runs;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public sealed record Input(string Order, string What = "");

    private TaskCompletionSource EndOf(string what) => _ends.GetOrAdd(what, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    private async Task<None> RunAsync(PortaqorContext context, Input input, CancellationToken stop)
    {
        Interlocked.Increment(ref _runs);
        var now = Interlocked.Increment(ref _running);
        for (var seen = _most; now > seen && Interlocked.CompareExchange(ref _most, now, seen) != seen; seen = _most) { }
        try
        {
            switch (input.What)
            {
                case "":
                    await Task.Delay(200, stop);
                    break;
                case "fail":
                    throw new InvalidOperationException("As asked.");
                case "hang":
                    await Task.Delay(TimeSpan.FromSeconds(20), CancellationToken.None);
                    break;
                case "hand over":
                    await context.Jobs.StartAsync("finish", input with { What = "job" }, stop);
                    break;
                default:
                    await EndOf(input.What).Task.WaitAsync(stop);
                    break;
            }

            return None.Value;
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    private void Register(PortaqorBuilder p)
    {
        p.Operation<Input, None>("save").WithoutRecord("test").Allow(Rule.SignedIn()).Exclusive("order", input => input.Order).Handle(RunAsync);
        p.Operation<Input, None>("short").WithoutRecord("test").Allow(Rule.SignedIn()).TimeLimit(TimeSpan.FromSeconds(1)).Exclusive("order", input => input.Order).Handle(RunAsync);
        p.Operation<Input, None>("patient").WithoutRecord("test").Allow(Rule.SignedIn()).TimeLimit(TimeSpan.FromSeconds(8)).Exclusive("order", input => input.Order, WhenBusy.Queue).Handle(RunAsync);
        p.Job<Input, None>("finish").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Exclusive("order", input => input.Order).Handle(RunAsync);
        p.Job<Input, None>("send").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Exclusive("order", input => input.Order).Handle(RunAsync);
        p.Job<Input, None>("print").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Exclusive("order", input => input.Order, WhenBusy.Queue).Handle(RunAsync);
    }

    private static string OutcomeOf(PageAnswer answer) => answer.Status < 300 ? "done" : $"{answer.Outcome} {(answer.Json.TryGetProperty("reason", out var reason) ? reason.GetString() : null)}".Trim();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cleanup_keeps_the_key_from_queued_jobs_and_operations_on_other_instances(bool fails)
    {
        await using var world = await PageWorld.StartAsync(postgres, p =>
        {
            Register(p);
            p.Job<Input, None>("reserve").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages()
                .Exclusive("order", input => input.Order, WhenBusy.Queue)
                .OnEnded([JobEnd.Failed], async (_, _, token) =>
                {
                    EndOf("cleanup").TrySetResult();
                    await EndOf("released").Task.WaitAsync(token);
                    if (fails) throw new PermanentJobException("Could not undo.");
                })
                .Handle(async (_, _, token) =>
                {
                    EndOf("first").TrySetResult();
                    await EndOf("fail first").Task.WaitAsync(token);
                    throw new PermanentJobException("Undo this.");
                });
        }, instances: 2);
        Assert.Equal(202, (await world.StartJobAsync(Ada, "reserve", new Input("A100"))).Status);
        await EndOf("first").Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.Equal(202, (await world.StartJobAsync(Ben, "print", new Input("A100", "second"), on: world.Second)).Status);
        EndOf("fail first").SetResult();
        await EndOf("cleanup").Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        try
        {
            Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.exclusive_lock l JOIN portaqor.job j ON j.id = l.job_id WHERE j.job_type = 'ended:reserve' AND j.lock_checked"));
            Assert.Equal("409 conflict busy", OutcomeOf(await world.RunAsync(Ben, "save", new Input("A100"), on: world.Second)));
            Assert.Equal(0, _runs);
            Assert.Equal("queued", await world.QueryAsync<string>("SELECT state FROM portaqor.job WHERE job_type = 'print'"));
        }
        finally
        {
            EndOf("released").TrySetResult();
            EndOf("second").TrySetResult();
        }

        await Eventually.PassesAsync(async () => Assert.Equal("succeeded", await world.QueryAsync<string>("SELECT state FROM portaqor.job WHERE job_type = 'print'")));
        Assert.Equal(fails ? "failed" : "succeeded", await world.QueryAsync<string>("SELECT state FROM portaqor.job WHERE job_type = 'ended:reserve'"));
        Assert.Equal(0L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.exclusive_lock"));
        Assert.Equal(200, (await world.RunAsync(Ada, "save", new Input("A100"))).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cleanup_can_opt_out_and_a_notice_alone_takes_no_key(bool release)
    {
        await using var world = await PageWorld.StartAsync(postgres, p =>
        {
            Register(p);
            var job = p.Job<Input, None>("report").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages()
                .Exclusive("order", input => input.Order).NotifyStarter();
            if (release) job.OnEnded((_, _, token) => EndOf("release").Task.WaitAsync(token)).ReleaseLockBeforeEndHandler();
            else job.OnEnded([JobEnd.Failed], (_, _, _) => throw new InvalidOperationException("Only a failure."));
            job.Handle((_, _, _) => Task.FromResult(None.Value));
        });
        try
        {
            Assert.Equal(202, (await world.StartJobAsync(Ada, "report", new Input("A100"))).Status);
            await Eventually.PassesAsync(async () => Assert.Equal(1L, await world.QueryAsync<long>(
                "SELECT count(*) FROM portaqor.job WHERE job_type = 'ended:report' AND lock_hash IS NULL AND attempt > 0")));
            Assert.Equal(200, (await world.RunAsync(Ada, "save", new Input("A100"))).Status);
        }
        finally
        {
            EndOf("release").TrySetResult();
        }
    }

    [Fact]
    public async Task Of_two_job_types_and_an_operation_on_two_instances_one_runs()
    {
        await using var world = await PageWorld.StartAsync(postgres, Register, instances: 2);
        for (var round = 0; round < 3; round++)
        {
            var input = new Input($"A{round}", $"round {round}");
            var calls = Enumerable.Range(0, 12).Select(number =>
            {
                var host = number % 2 == 0 ? world.First : world.Second;
                return (number % 3) switch
                {
                    0 => world.RunAsync(Ada, "save", input, on: host),
                    1 => world.StartJobAsync(Ben, "finish", input, on: host),
                    _ => world.StartJobAsync(Ada, "send", input, on: host),
                };
            }).ToArray();
            // A winning job returns 202 while its handler still owns the lock. Count the refusals themselves so that the last
            // request cannot arrive after we let the winner finish.
            await Eventually.PassesAsync(async () =>
            {
                var completed = await Task.WhenAll(calls.Where(call => call.IsCompleted));
                Assert.Equal(11, completed.Count(answer => OutcomeOf(answer) == "409 conflict busy"));
            });
            await Eventually.TrueAsync(() => _runs == round + 1, what: "the first one");
            EndOf(input.What).SetResult();
            var outcomes = (await Task.WhenAll(calls)).Select(OutcomeOf).ToList();
            Assert.Equal(["409 conflict busy", "done"], outcomes.Distinct().Order());
            Assert.Single(outcomes, "done");
            await Eventually.PassesAsync(async () => Assert.Equal(0L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.exclusive_lock")));
        }

        Assert.Equal((1, 3), (_most, _runs));
    }

    [Fact]
    public async Task A_repeated_call_gets_its_answer_and_no_conflict_with_itself()
    {
        await using var world = await PageWorld.StartAsync(postgres, Register, instances: 2);
        var (save, start) = (NewKey(), NewKey());
        Assert.Equal(200, (await world.RunAsync(Ada, "save", new Input("A100"), save)).Status);
        var job = await world.StartJobAsync(Ada, "finish", new Input("A100", "long"), start);
        Assert.Equal(202, job.Status);
        Assert.Equal(200, (await world.RunAsync(Ada, "save", new Input("A100"), save, on: world.Second)).Status);
        var again = await world.StartJobAsync(Ada, "finish", new Input("A100", "long"), start, on: world.Second);
        Assert.Equal((202, job.Text), (again.Status, again.Text));

        // A refused call has done nothing, so its key can be used once more.
        var refused = NewKey();
        Assert.Equal("409 conflict busy", OutcomeOf(await world.RunAsync(Ada, "save", new Input("A100"), refused)));
        EndOf("long").SetResult();
        await Eventually.PassesAsync(async () => Assert.Equal("done", OutcomeOf(await world.RunAsync(Ada, "save", new Input("A100"), refused))));
    }

    [Fact]
    public async Task An_operation_waits_for_its_turn_and_checks_its_caller_again()
    {
        await using var world = await PageWorld.StartAsync(postgres, Register, instances: 2);
        var first = world.RunAsync(Ada, "save", new Input("A100", "first"));
        await Eventually.TrueAsync(() => _runs == 1, what: "the first call");
        var (ada, ben) = (world.RunAsync(Ada, "patient", new Input("A100"), on: world.Second), world.RunAsync(Ben, "patient", new Input("A100")));
        var queued = await world.StartJobAsync(Ada, "print", new Input("A100"));
        Assert.Equal(202, queued.Status);
        await Task.Delay(500, Token);
        Assert.Equal((1, false, false), (_runs, ada.IsCompleted, ben.IsCompleted));

        // While Ben waits, the right goes.
        world.Access.Refused[Ben] = true;
        EndOf("first").SetResult();
        Assert.Equal("done", OutcomeOf(await first));
        Assert.Equal("done", OutcomeOf(await ada));
        Assert.Equal("403 denied", (await ben).Outcome);
        await Eventually.PassesAsync(async () => Assert.Equal("succeeded", await world.QueryAsync<string>("SELECT state FROM portaqor.job")));
        Assert.Equal((1, 3), (_most, _runs));
        Assert.Equal(0L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.exclusive_lock"));

        // Half of the time limit is for waiting, and the refusal says why.
        _ = world.StartJobAsync(Ada, "finish", new Input("A100", "long"));
        await Eventually.TrueAsync(() => _runs == 4, what: "the job");
        var since = TimeProvider.System.GetTimestamp();
        Assert.Equal("409 conflict busy", OutcomeOf(await world.RunAsync(Ada, "patient", new Input("A100"))));
        Assert.InRange(TimeProvider.System.GetElapsedTime(since).TotalSeconds, 2, 6);
        EndOf("long").SetResult();
    }

    [Fact]
    public async Task A_failed_operation_frees_its_key_and_one_that_cannot_be_stopped_keeps_it()
    {
        await using var world = await PageWorld.StartAsync(postgres, Register);
        Assert.Equal("500 failed", OutcomeOf(await world.RunAsync(Ada, "save", new Input("A100", "fail"))));
        Assert.Equal("done", OutcomeOf(await world.RunAsync(Ada, "save", new Input("A100"))));

        Assert.Equal("409 outcome_unknown", OutcomeOf(await world.RunAsync(Ada, "short", new Input("A100", "hang"))));
        Assert.Equal("409 conflict busy", OutcomeOf(await world.RunAsync(Ada, "save", new Input("A100"))));
        // As after a killed process: nobody frees it, and its time ends.
        await world.QueryAsync<object>("WITH x AS (UPDATE portaqor.exclusive_lock SET until = now() - interval '1 second' RETURNING 1) SELECT count(*) FROM x");
        Assert.Equal("done", OutcomeOf(await world.RunAsync(Ada, "save", new Input("A100"))));
    }

    [Fact]
    public async Task An_operation_hands_its_key_over_to_the_job_that_it_starts()
    {
        await using var world = await PageWorld.StartAsync(postgres, Register);
        Assert.Equal("done", OutcomeOf(await world.RunAsync(Ada, "save", new Input("A100", "hand over"))));
        Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.exclusive_lock l JOIN portaqor.job j ON j.id = l.job_id WHERE l.until IS NULL"));
        Assert.Equal("409 conflict busy", OutcomeOf(await world.RunAsync(Ada, "save", new Input("A100"))));
        EndOf("job").SetResult();
        await Eventually.PassesAsync(async () => Assert.Equal("done", OutcomeOf(await world.RunAsync(Ada, "save", new Input("A100")))));
    }
}
