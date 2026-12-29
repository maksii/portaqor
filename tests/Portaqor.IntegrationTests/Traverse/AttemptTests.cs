using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>How one attempt runs and ends.</summary>
public sealed class AttemptTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.NewGuid();

    /// <summary>Failed attempts are repeated at once, so that a test need not wait ten seconds.</summary>
    private static async Task HurryAsync(JobLab lab, Guid job) =>
        await lab.ExecuteAsync("UPDATE portaqor.job SET run_after = now() - interval '5 seconds' WHERE id = $1 AND state = 'queued'", job);

    private static async Task RunUntilAsync(JobLab lab, Guid job, string state, TimeSpan? within = null) => await Eventually.PassesAsync(async () =>
    {
        await HurryAsync(lab, job);
        Assert.Equal(state, await lab.StateAsync(job));
    }, within);

    [Fact]
    public async Task The_timeline_shows_a_failure_a_wait_and_the_success()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("approval")
            .Handle(async (c, input, cancellationToken) =>
            {
                if (c.Attempt == 1) throw new InvalidOperationException("The first one fails with hunter2.");
                var approval = await c.WaitForAsync<Note>("approval", TimeSpan.FromMinutes(1), cancellationToken);
                return new Answer($"{input.Text} {approval.Value.Text}");
            }));
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("order", new Note("chairs"), Ada);
        await RunUntilAsync(lab, job, "waiting");
        await instance.Call(Ada).Jobs.SendInputAsync(job, "approval", new Note("yes"), JobLab.Token);
        await lab.WaitForAsync(job, "succeeded");

        Assert.Equal(["started 1", "attempt_failed 1", "started 2", "waiting 2", "input 2", "started 3", "succeeded 3"],
            await lab.ListAsync("SELECT kind, attempt FROM portaqor.job_timeline WHERE job_id = $1 ORDER BY seq", job));
        Assert.Equal(3L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_timeline WHERE job_id = $1 AND duration_ms >= 0", job));
        var error = await lab.ScalarAsync<string>("SELECT detail->>'error' FROM portaqor.job_timeline WHERE job_id = $1 AND kind = 'attempt_failed'", job);
        Assert.Equal("InvalidOperationException: The first one fails with ***.", error);
        Assert.Equal("""{"text": "chairs yes", "number": 0}""", await lab.ScalarAsync<string>("SELECT result::text FROM portaqor.job WHERE id = $1", job));
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData(2, 2)]
    public async Task A_job_fails_after_its_attempts_and_staff_start_it_again(int? attempts, int expected)
    {
        var isRepaired = false;
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            var job = p.Job<Note, Answer>("broken").WithoutRecord("test").Allow(Rule.SignedIn());
            if (attempts is { } count) job.Attempts(count);
            job.Handle((_, _, _) => isRepaired ? Task.FromResult(new Answer("done")) : throw new InvalidOperationException("broken"));
        });
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("broken", new Note(""), Ada);
        await RunUntilAsync(lab, job, "failed");

        Assert.Equal(expected, await lab.ScalarAsync<int>("SELECT failures FROM portaqor.job WHERE id = $1", job));
        Assert.Equal(expected - 1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_timeline WHERE job_id = $1 AND kind = 'attempt_failed'", job));

        isRepaired = true;
        var work = instance.Units.Begin();
        Get<IJobControl>(instance).Retry(work, job, "staff:1");
        await work.CommitAsync(JobLab.Token);
        await lab.WaitForAsync(job, "succeeded");
        Assert.Equal("staff:1", await lab.ScalarAsync<string>("SELECT detail->>'by' FROM portaqor.job_timeline WHERE job_id = $1 AND kind = 'retried'", job));

        work = instance.Units.Begin();
        Get<IJobControl>(instance).Retry(work, job, "staff:1");
        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => work.CommitAsync(JobLab.Token))).Code);
    }

    /// <summary>Such a line is what an operator has, so it must be found by the site and by the contact.</summary>
    [Fact]
    public async Task The_line_about_a_broken_attempt_says_environment_site_and_originator()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("note").WithoutRecord("test").Allow(Rule.SignedIn())
            .Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var instance = await lab.StartAsync(new JobInstanceOptions { Services = services => services.AddSingleton<IRequestJournal>(new BrokenJournal()) });
        var contact = Guid.NewGuid();

        var job = await instance.StartJobAsync("note", new Note(""), contact);

        await Eventually.PassesAsync(() =>
        {
            var line = Assert.Single(lab.Logs, line => line.Contains($"The attempt of job note {job} of main/customers, contact:{contact:D}, broke.", StringComparison.Ordinal));
            // The staff page keeps only lines that are written in the scope of a call.
            Assert.Contains($"JobId={job}", line, StringComparison.Ordinal);
            return Task.CompletedTask;
        });
    }

    private sealed class BrokenJournal : IRequestJournal
    {
        public void Completed(CallState call, int? status, string? code, Exception? error) => throw new InvalidOperationException("Broken on purpose.");

        public void Refused(Configuration.SiteRuntime? site, string reference, RefusalReason reason, string? detail, System.Net.IPAddress? address, string? caller = null) =>
            throw new NotSupportedException();

        public void StreamLost(CallState call, ErrorCode code, RowReference? record, string reason) => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_pauses_between_attempts_grow()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("broken").WithoutRecord("test").Allow(Rule.SignedIn())
            .Handle((_, _, _) => throw new InvalidOperationException("broken")));
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("broken", new Note(""), Ada);
        foreach (var (failures, seconds) in new[] { (1, 10), (2, 30), (3, 120), (4, 600) })
        {
            await Eventually.PassesAsync(async () => Assert.Equal(
                $"queued {failures}", (await lab.ListAsync("SELECT state, failures FROM portaqor.job WHERE id = $1", job))[0]));
            var pause = await lab.ScalarAsync<double>("SELECT extract(epoch FROM run_after - now())::float8 FROM portaqor.job WHERE id = $1", job);
            Assert.InRange(pause, seconds * 0.8 - 2, seconds * 1.2);
            await HurryAsync(lab, job);
        }
    }

    [Fact]
    public async Task An_unavailable_service_gives_the_job_back_without_a_failure()
    {
        var calls = 0;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("busy").WithoutRecord("test").Allow(Rule.SignedIn()).Attempts(1)
            .Handle((_, _, _) => Interlocked.Increment(ref calls) switch
            {
                1 => throw new PortaqorException(ErrorCode.Unavailable, "Throttled.") { RetryAfter = TimeSpan.FromSeconds(120) },
                <= 6 => throw new PortaqorException(ErrorCode.Unavailable, "The service is away."),
                _ => Task.FromResult(new Answer("done")),
            }));
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("busy", new Note(""), Ada);
        await Eventually.PassesAsync(async () => Assert.Equal(1, await lab.ScalarAsync<int>("SELECT deferrals FROM portaqor.job WHERE id = $1 AND state = 'queued'", job)));
        // The other side asked for two minutes, so the job does not come back before.
        Assert.InRange(await lab.ScalarAsync<double>("SELECT extract(epoch FROM run_after - now())::float8 FROM portaqor.job WHERE id = $1", job), 115, 145);

        await RunUntilAsync(lab, job, "succeeded");
        Assert.Equal("6 0 7", (await lab.ListAsync("SELECT deferrals, failures, attempt FROM portaqor.job WHERE id = $1", job))[0]);
    }

    [Theory]
    [InlineData(ErrorCode.Unavailable, 120, 120)]
    [InlineData(ErrorCode.Conflict, 120, 120)]
    [InlineData(ErrorCode.Limited, 3 * 86_400, 86_400)]
    [InlineData(ErrorCode.Conflict, -5, 10)]
    public async Task A_handler_says_when_the_next_attempt_makes_sense(ErrorCode code, int asked, int expected)
    {
        var calls = 0;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("busy").WithoutRecord("test").Allow(Rule.SignedIn()).Attempts(2)
            .Handle((_, _, _) => Interlocked.Increment(ref calls) == 1
                ? throw new PortaqorException(code, "Come back later.") { RetryAfter = TimeSpan.FromSeconds(asked) }
                : Task.FromResult(new Answer("done"))));
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("busy", new Note(""), Ada);
        var failures = code is ErrorCode.Unavailable ? 0 : 1;
        await Eventually.PassesAsync(async () => Assert.Equal(
            $"queued 1 {failures}", (await lab.ListAsync("SELECT state, attempt, failures FROM portaqor.job WHERE id = $1", job))[0]));
        var pause = await lab.ScalarAsync<double>("SELECT extract(epoch FROM run_after - now())::float8 FROM portaqor.job WHERE id = $1", job);
        Assert.InRange(pause, (asked < 0 ? expected * 0.8 : expected) - 5, expected * 1.2);

        await HurryAsync(lab, job);
        await lab.WaitForAsync(job, "succeeded");
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Failed_items_are_listed_beside_the_result()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("import").WithoutRecord("test").Allow(Rule.SignedIn())
            .Handle((c, input, _) =>
            {
                c.PartlySucceeded(input.Text == "all good" ? [] : [new ItemFailure(3, "The number is missing."), new ItemFailure(7, "denied")]);
                return Task.FromResult(new Answer("2 of 10 failed"));
            }));
        var instance = await lab.StartAsync();
        var partly = await instance.StartJobAsync("import", new Note("some bad"), Ada);
        var fully = await instance.StartJobAsync("import", new Note("all good"), Ada);
        await lab.WaitForAsync(partly, "partly_succeeded");
        await lab.WaitForAsync(fully, "succeeded");

        var wire = await WireAsync(instance, partly);
        Assert.Equal("""[{"index":3,"reason":"The number is missing."},{"index":7,"reason":"denied"}]""", wire.GetProperty("failures").GetRawText().Replace(": ", ":", StringComparison.Ordinal).Replace(", ", ",", StringComparison.Ordinal));
        Assert.Equal("2 of 10 failed", wire.GetProperty("result").GetProperty("text").GetString());
        Assert.False((await WireAsync(instance, fully)).TryGetProperty("failures", out _));
    }

    [Fact]
    public async Task The_text_of_a_permanent_error_is_shown_and_no_other_text()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("import").WithoutRecord("test").Allow(Rule.SignedIn()).Attempts(1)
            .Handle((_, input, _) => throw (input.Text == "permanent" ? new PermanentJobException("The file has no header.") : new InvalidOperationException("server42 is down"))));
        var instance = await lab.StartAsync();
        var permanent = await instance.StartJobAsync("import", new Note("permanent"), Ada);
        var other = await instance.StartJobAsync("import", new Note("other"), Ada);
        await lab.WaitForAsync(permanent, "failed");
        await lab.WaitForAsync(other, "failed");

        Assert.Equal("The file has no header.", (await WireAsync(instance, permanent)).GetProperty("message").GetString());
        Assert.DoesNotContain("server42", (await WireAsync(instance, other)).GetRawText(), StringComparison.Ordinal);
        Assert.Equal("failed", (await WireAsync(instance, other)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Invalid_and_denied_end_the_job_at_once()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("strict").WithoutRecord("test").Allow(Rule.SignedIn())
            .Handle((_, input, _) => throw new PortaqorException(Enum.Parse<ErrorCode>(input.Text), "no")));
        var instance = await lab.StartAsync();
        var invalid = await instance.StartJobAsync("strict", new Note("Invalid"), Ada);
        var denied = await instance.StartJobAsync("strict", new Note("Denied"), Ada);
        await lab.WaitForAsync(invalid, "failed");
        await lab.WaitForAsync(denied, "denied");
        Assert.Equal(["started", "failed"], await lab.TimelineAsync(invalid));
        Assert.Equal(["started", "denied"], await lab.TimelineAsync(denied));
    }

    [Theory]
    [InlineData("permanent", "failed", "failed")]
    [InlineData("invalid", "failed", "invalid")]
    [InlineData("denied", "denied", "denied")]
    [InlineData("repeated", "failed", "conflict")]
    public async Task The_reason_and_details_of_a_failed_job_reach_its_page(string kind, string state, string code)
    {
        var closed = new { LineIds = new[] { 1, 2 }, Name = "a\0b" };
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("copy").WithoutRecord("test").Allow(Rule.SignedIn())
            .Attempts(1)
            .Handle((_, input, _) => throw (input.Text switch
            {
                "permanent" => new PermanentJobException("Two lines are closed.") { Reason = "lines_closed", Details = closed },
                "invalid" => new PortaqorException(ErrorCode.Invalid, "server42") { Reason = "lines_closed", Details = closed },
                "denied" => new PortaqorException(ErrorCode.Denied, "server42") { Reason = "lines_closed", Details = closed },
                _ => (Exception)new PortaqorException(ErrorCode.Conflict, "server42") { Reason = "lines_closed", Details = closed },
            })));
        var instance = await lab.StartAsync();
        var id = await instance.StartJobAsync("copy", new Note(kind), Ada);
        await lab.WaitForAsync(id, state);

        var page = await WireAsync(instance, id);

        Assert.Equal((state, code, "lines_closed"), (page.GetProperty("state").GetString(), page.GetProperty("code").GetString(), page.GetProperty("reason").GetString()));
        Assert.Equal([1, 2], page.GetProperty("details").GetProperty("lineIds").EnumerateArray().Select(line => line.GetInt32()));
        Assert.Equal("a\uFFFDb", page.GetProperty("details").GetProperty("name").GetString());
        Assert.DoesNotContain("server42", page.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(FailureDisclosure.CodeOnly)]
    [InlineData(FailureDisclosure.ReasonOnly)]
    public async Task A_job_can_keep_failure_data_out_of_storage_and_page_answers(FailureDisclosure policy)
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("copy").WithoutRecord("test").Allow(Rule.SignedIn())
            .FailureDisclosure(policy).Handle((context, input, _) =>
            {
                if (input.Text == "partial")
                {
                    context.PartlySucceeded([new ItemFailure(1, "private") { Key = "secret" }]);
                    return Task.FromResult(new Answer("done"));
                }

                if (input.Text == "invalid") throw PortaqorException.InvalidField("line", "private");
                if (input.Text == "denied") throw new PortaqorException(ErrorCode.Denied, "private");
                throw new PermanentJobException("private") { Reason = "closed", Details = new { Secret = 42 } };
            }));
        var instance = await lab.StartAsync();
        foreach (var kind in new[] { "permanent", "invalid", "denied", "partial" })
        {
            var id = await instance.StartJobAsync("copy", new Note(kind), Ada);
            await lab.WaitForAsync(id, kind switch { "partial" => "partly_succeeded", "denied" => "denied", _ => "failed" });
            var page = await WireAsync(instance, id);
            foreach (var field in new[] { "message", "fields", "details", "failures", "detailsOmitted" }) Assert.False(page.TryGetProperty(field, out _), field);
            Assert.Equal(kind == "permanent" && policy == FailureDisclosure.ReasonOnly, page.TryGetProperty("reason", out _));
            Assert.True(await lab.ScalarAsync<bool>("SELECT item_failures IS NULL FROM portaqor.job WHERE id = $1", id));
            Assert.False(await lab.ScalarAsync<bool>("SELECT EXISTS (SELECT FROM portaqor.job_timeline WHERE job_id = $1 AND detail::text LIKE '%private%')", id));
        }
    }

    [Fact]
    public async Task Only_a_watcher_gets_failure_details_after_a_reload_and_only_up_to_four_KB()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("copy").WithoutRecord("test").Allow(Rule.SignedIn()).Watch(Rule.Owner())
            .Handle((context, input, _) =>
            {
                if (input.Text == "partial")
                {
                    context.PartlySucceeded([new ItemFailure(3, "closed") { Key = "line_A" }]);
                    return Task.FromResult(new Answer("done"));
                }

                // Two more bytes for the quotes in JSON.
                throw new PermanentJobException("Closed.") { Reason = "closed", Details = new string('x', input.Text == "fits" ? 4094 : 4095) };
            }));
        var instance = await lab.StartAsync();
        var fits = await instance.StartJobAsync("copy", new Note("fits"), Ada);
        var large = await instance.StartJobAsync("copy", new Note("large"), Ada);
        var partial = await instance.StartJobAsync("copy", new Note("partial"), Ada);
        await lab.WaitForAsync(fits, "failed");
        await lab.WaitForAsync(large, "failed");
        await lab.WaitForAsync(partial, "partly_succeeded");

        var reader = lab.Add();
        var access = Get<IJobAccess>(reader);
        foreach (var id in new[] { fits, large, partial })
        {
            var denied = await Assert.ThrowsAsync<PortaqorException>(() => access.FindAsync(reader.Call(Guid.NewGuid()), id, JobAction.Watch, null, TimeSpan.Zero, JobLab.Token));
            Assert.Equal(ErrorCode.Denied, denied.Code);
        }

        Assert.Equal(4094, (await WireAsync(reader, fits)).GetProperty("details").GetString()!.Length);
        var omitted = await WireAsync(reader, large);
        Assert.Equal("closed", omitted.GetProperty("reason").GetString());
        Assert.True(omitted.GetProperty("detailsOmitted").GetBoolean());
        Assert.False(omitted.TryGetProperty("details", out _));
        Assert.Equal("line_A", (await WireAsync(reader, partial)).GetProperty("failures")[0].GetProperty("key").GetString());
    }

    [Fact]
    public async Task Staff_do_not_read_what_somebody_answered_to_a_waiting_job()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("import").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("account").Handle(async (context, _, stop) =>
        {
            var account = await context.WaitForAsync<Note>("account", TimeSpan.FromMinutes(5), stop);
            throw PortaqorException.InvalidField("text", $"{account.Value.Text} is closed.");
        }));
        var instance = await lab.StartAsync();
        var id = await instance.StartJobAsync("import", new Note("start"), Ada);
        await lab.WaitForAsync(id, "waiting");
        await instance.Call(Ada).Jobs.SendInputAsync(id, "account", new Note("DE02120300000000202051"), JobLab.Token);
        await lab.WaitForAsync(id, "failed");

        var shown = await lab.ScalarAsync<string>("SELECT detail->>'error' FROM portaqor.job_timeline WHERE job_id = $1 AND kind = 'failed'", id);
        Assert.Contains("Refused fields: text ([entered value] is closed.).", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("DE02", shown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_fields_that_a_job_refuses_reach_its_page()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("import").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, input, _) => throw (input.Text switch
        {
            "one" => PortaqorException.InvalidField("text", "This number is not in use.\0"),
            "many" => PortaqorException.InvalidFields(Enumerable.Range(1, 60).ToDictionary(number => $"rows[{number}]", _ => Enumerable.Repeat(new string('m', 600), 12).ToArray())),
            "entered" => PortaqorException.InvalidField("text", $"{input.Text} is not a name."),
            "secret" => PortaqorException.InvalidField("text", "Refused by https://ada:hunter2@files.example.com."),
            _ => new PortaqorException(ErrorCode.Invalid, "server42 said no"),
        })));
        var instance = await lab.StartAsync();

        var one = await EndAsync("one");
        Assert.Equal(("failed", "invalid"), (one.GetProperty("state").GetString(), one.GetProperty("code").GetString()));
        var refused = Assert.Single(one.GetProperty("fields").EnumerateObject());
        Assert.Equal(("text", "This number is not in use.\uFFFD"), (refused.Name, Assert.Single(refused.Value.EnumerateArray()).GetString()));
        Assert.False(one.TryGetProperty("message", out _));

        // As many as the answer to a call holds.
        var many = (await EndAsync("many")).GetProperty("fields").EnumerateObject().ToList();
        Assert.Equal(50, many.Count);
        Assert.All(many, field => Assert.Equal((10, 501), (field.Value.GetArrayLength(), field.Value[0].GetString()!.Length)));

        Assert.DoesNotContain("hunter2", (await EndAsync("secret")).GetRawText(), StringComparison.Ordinal);

        // The page of the person shows the value, and staff read the reason without it.
        Assert.Contains("entered is not a name", (await EndAsync("entered")).GetRawText(), StringComparison.Ordinal);
        Assert.Contains("Refused fields: text ([entered value] is not a name.).", await lab.ScalarAsync<string>(
            "SELECT detail->>'error' FROM portaqor.job_timeline WHERE kind = 'failed' ORDER BY seq DESC LIMIT 1"), StringComparison.Ordinal);

        // Nobody wrote this one for a page.
        var other = await EndAsync("other");
        Assert.False(other.TryGetProperty("fields", out _));
        Assert.DoesNotContain("server42", other.GetRawText(), StringComparison.Ordinal);

        async Task<JsonElement> EndAsync(string text)
        {
            var job = await instance.StartJobAsync("import", new Note(text), Ada);
            await lab.WaitForAsync(job, "failed");
            Assert.Equal(["started", "failed"], await lab.TimelineAsync(job));
            return await WireAsync(instance, job);
        }
    }

    [Fact]
    public async Task Cancelling_asks_a_polite_handler_and_ends_a_deaf_one()
    {
        using var release = new ManualResetEventSlim();
        var gate = new TaskCompletionSource();
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.Job<Note, Answer>("polite").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (_, _, cancellationToken) =>
            {
                await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
                return new Answer("");
            });
            p.Job<Note, Answer>("deaf").WithoutRecord("test").Allow(Rule.SignedIn()).TimeLimit(TimeSpan.FromSeconds(3)).Handle(async (c, _, _) =>
            {
                // Blocks its thread and ignores the token.
                release.Wait(CancellationToken.None);
                gate.TrySetResult();
                await c.StepAsync("late", (_, _) => Task.FromResult(1), CancellationToken.None);
                return new Answer("late");
            });
        });
        var instance = await lab.StartAsync();
        var polite = await instance.StartJobAsync("polite", new Note(""), Ada);
        var deaf = await instance.StartJobAsync("deaf", new Note(""), Ada);
        await lab.WaitForAsync(polite, "running");
        await lab.WaitForAsync(deaf, "running");
        await instance.Call(Ada).Jobs.CancelAsync(polite, JobLab.Token);
        await instance.Call(Ada).Jobs.CancelAsync(deaf, JobLab.Token);

        await lab.WaitForAsync(polite, "cancelled", TimeSpan.FromSeconds(2));
        Assert.Equal("running", await lab.StateAsync(deaf));
        await lab.WaitForAsync(deaf, "cancelled", TimeSpan.FromSeconds(8));
        release.Set();
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(5), JobLab.Token);
        await Task.Delay(300, JobLab.Token);
        Assert.Equal(["started", "cancel_requested", "cancelled"], await lab.TimelineAsync(deaf));
        Assert.Equal("contact", await lab.ScalarAsync<string>("SELECT cancel_requested_by FROM portaqor.job WHERE id = $1", deaf));
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_step"));
        // Nothing happens when it has ended.
        await instance.Call(Ada).Jobs.CancelAsync(deaf, JobLab.Token);
    }

    [Fact]
    public async Task A_handler_that_ignores_its_time_limit_is_left_alone()
    {
        var effects = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("endless").WithoutRecord("test").Allow(Rule.SignedIn()).TimeLimit(TimeSpan.FromSeconds(1)).Attempts(1)
            .Handle(async (c, _, _) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(3), CancellationToken.None);
                try
                {
                    await c.StepAsync("late", (_, _) => Task.FromResult(1), CancellationToken.None);
                    effects.Enqueue("a step after the end");
                }
                catch (OperationCanceledException)
                {
                    effects.Enqueue("refused");
                }

                return new Answer("late");
            }));
        var instance = await lab.StartAsync(new JobInstanceOptions { Workers = 1 });
        var job = await instance.StartJobAsync("endless", new Note(""), Ada);
        await lab.WaitForAsync(job, "failed", TimeSpan.FromSeconds(2.8));
        Assert.Equal("time_limit", await lab.ScalarAsync<string>("SELECT error_code FROM portaqor.job WHERE id = $1", job));
        await Eventually.TrueAsync(() => !effects.IsEmpty, what: "the late step");
        Assert.Equal(["refused"], effects);
        Assert.Null(await lab.ScalarAsync<string>("SELECT result::text FROM portaqor.job WHERE id = $1", job));
    }

    [Fact]
    public async Task A_job_keeps_the_context_of_the_call_that_started_it()
    {
        var seen = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.AdditionalInformation("page", 100);
            p.Job<Note, Answer>("who").WithoutRecord("test").Allow(Rule.Roles("Reader")).Handle((c, _, _) =>
            {
                seen.Enqueue($"{c.Originator.ContactId} {c.Site.Name} {c.Reference} {c.Information["page"]} {c.Authorization.Rule} {string.Join(',', c.Authorization.Roles)}");
                return Task.FromResult(new Answer(""));
            });
        });
        lab.Access.Roles(Ada, "customers", "Reader");
        // Stored by one instance, which is gone when another one runs the job.
        var first = lab.Add();
        var call = first.Call(Ada);
        var job = await first.StartJobAsync("who", new Note(""), call, start => start with { Information = new Dictionary<string, string> { ["page"] = "/orders" } });
        await first.DisposeAsync();
        await lab.StartAsync();
        await lab.WaitForAsync(job, "succeeded");
        Assert.Equal([$"{Ada} customers {call.Reference} /orders roles(Reader) Reader"], seen);
    }

    [Fact]
    public async Task Log_lines_name_site_contact_and_job_and_no_input()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("logs").WithoutRecord("test").Allow(Rule.SignedIn())
            .Handle((c, _, _) =>
            {
                c.Logger.Log<string>(LogLevel.Information, default, "A line of the handler.", null, (text, _) => text);
                return Task.FromResult(new Answer(""));
            }));
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("logs", new Note("a private text"), Ada);
        await lab.WaitForAsync(job, "succeeded");
        var line = Assert.Single(lab.Logs, line => line.Contains("A line of the handler.", StringComparison.Ordinal));
        foreach (var part in new[] { "Environment=main", "Site=customers", $"Originator=contact:{Ada}", "Work=job logs", $"JobId={job}", "Reference=" }) Assert.Contains(part, line, StringComparison.Ordinal);
        Assert.DoesNotContain(lab.Logs, entry => entry.Contains("a private text", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Detailed_logging_shows_only_the_declared_fields_of_the_input()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Answer, Answer>("logs").WithoutRecord("test").Allow(Rule.SignedIn()).Logs(input => new { input.Number })
            .Handle((_, _, _) => Task.FromResult(new Answer("a private result"))));
        var instance = await lab.StartAsync(new JobInstanceOptions { Services = services => services.AddSingleton<ILogSwitches>(new Detailed()) });
        await lab.WaitForAsync(await instance.StartJobAsync("logs", new Answer("a private text", 4711), Ada), "succeeded");
        Assert.Contains(lab.Logs, line => line.Contains("Input {\"number\":4711}", StringComparison.Ordinal));
        Assert.DoesNotContain(lab.Logs, line => line.Contains("private", StringComparison.Ordinal));
    }

    private sealed class Detailed : ILogSwitches
    {
        public bool IsDetailed(CallState call) => true;

        public void Add(UnitOfWork work, LogSwitch entry) => throw new NotSupportedException();

        public void End(UnitOfWork work, Guid id) => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_end_of_a_job_is_audited_once()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.Job<Note, Answer>("plain").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((c, _, _) =>
            {
                c.AddAuditNote("one row");
                return c.Attempt == 1 ? throw new InvalidOperationException("again") : Task.FromResult(new Answer(""));
            });
            p.Job<Note, Answer>("strict").WithoutRecord("test").Allow(Rule.SignedIn()).RequireAudit().Handle((c, _, _) =>
                c.Attempt == 1 ? throw new InvalidOperationException("again") : Task.FromResult(new Answer("")));
        });
        var instance = await lab.StartAsync();
        var plain = await instance.StartJobAsync("plain", new Note(""), Ada);
        var strict = await instance.StartJobAsync("strict", new Note(""), Ada);
        await RunUntilAsync(lab, plain, "succeeded");
        await RunUntilAsync(lab, strict, "succeeded");
        const string Entries = "SELECT operation, originator_kind, outcome, rule, detail::text FROM portaqor.audit_entry WHERE job_id = $1 ORDER BY id";
        Assert.Equal(["job plain contact succeeded signed-in {\"notes\": [\"one row\"]}"], await lab.ListAsync(Entries, plain));
        // Each attempt states its intention, because each can change something.
        Assert.Equal(["job strict contact attempt_failed signed-in -", "job strict contact succeeded signed-in -"], await lab.ListAsync(Entries, strict));
    }

    [Fact]
    public async Task A_job_with_required_audit_does_not_run_when_the_audit_cannot_be_stored()
    {
        var runs = 0;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("strict").WithoutRecord("test").Allow(Rule.SignedIn()).RequireAudit().Handle((_, _, _) =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(new Answer(""));
        }));
        await lab.ExecuteAsync("ALTER TABLE portaqor.audit_entry ADD CONSTRAINT no_audit CHECK (operation <> 'job strict') NOT VALID");
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("strict", new Note(""), Ada);
        await Eventually.PassesAsync(async () => Assert.NotEqual("running", await lab.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1 AND attempt > 0", job) ?? "running"));
        Assert.Equal(0, runs);
        await lab.ExecuteAsync("ALTER TABLE portaqor.audit_entry DROP CONSTRAINT no_audit");
        await RunUntilAsync(lab, job, "succeeded");
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task A_result_that_cannot_be_stored_fails_the_job()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("big").WithoutRecord("test").Allow(Rule.SignedIn()).Attempts(1)
            .Handle((_, _, _) => Task.FromResult(new Answer("fine"))));
        await lab.ExecuteAsync("ALTER TABLE portaqor.job ADD CONSTRAINT no_result CHECK (result IS NULL) NOT VALID");
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("big", new Note(""), Ada);
        await lab.WaitForAsync(job, "failed");
        Assert.Equal(["started", "failed"], await lab.TimelineAsync(job));
    }

    [Fact]
    public async Task A_step_has_the_same_key_after_a_lost_worker_a_failure_and_a_wait()
    {
        var keys = new ConcurrentQueue<(Guid Job, string Step, int Attempt, string Key)>();
        JobLab lab = null!;
        await using var made = lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go")
            .Handle(async (c, _, cancellationToken) =>
            {
                await c.StepAsync("send", async (step, token) =>
                {
                    keys.Enqueue((c.JobId, "send", c.Attempt, step.IdempotencyKey));
                    if (c.Attempt == 1)
                    {
                        // The worker is lost in the middle of the step: its lease ends, and another one has the job.
                        await lab.ExecuteAsync("UPDATE portaqor.job SET worker_id = gen_random_uuid(), lease_until = now() - interval '1 second' WHERE id = $1", c.JobId);
                        await Task.Delay(TimeSpan.FromMinutes(1), token);
                    }

                    if (c.Attempt == 2) throw new InvalidOperationException("The service answered nothing.");
                    return 1;
                }, cancellationToken);
                await c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), cancellationToken);
                await c.StepAsync("confirm", (step, _) =>
                {
                    keys.Enqueue((c.JobId, "confirm", c.Attempt, step.IdempotencyKey));
                    return c.Attempt == 4 ? throw new InvalidOperationException("Again nothing.") : Task.FromResult(1);
                }, cancellationToken);
                return new Answer("");
            }));
        var instance = await lab.StartAsync();
        var jobs = new[] { await instance.StartJobAsync("order", new Note(""), Ada), await instance.StartJobAsync("order", new Note(""), Ada) };
        foreach (var job in jobs)
        {
            await RunUntilAsync(lab, job, "waiting", TimeSpan.FromSeconds(30));
            await instance.Call(Ada).Jobs.SendInputAsync(job, "go", new Note(""), JobLab.Token);
            await RunUntilAsync(lab, job, "succeeded", TimeSpan.FromSeconds(30));
        }

        // Attempts 1 to 3 sent, 4 and 5 confirmed, each time with the key of the first try.
        Assert.Equal(["confirm 4", "confirm 5", "send 1", "send 2", "send 3"], keys.Where(key => key.Job == jobs[0]).Select(key => $"{key.Step} {key.Attempt}").Order());
        Assert.Equal(10, keys.Count);
        var distinct = keys.Select(key => (key.Job, key.Step, key.Key)).Distinct().ToList();
        Assert.Equal(4, distinct.Count);
        Assert.Equal(4, distinct.Select(key => key.Key).Distinct().Count());
    }

    private static async Task<JsonElement> WireAsync(JobInstance instance, Guid job) =>
        (await Get<IJobAccess>(instance).FindAsync(instance.Call(Ada), job, JobAction.Watch, null, TimeSpan.FromSeconds(30), JobLab.Token)).Wire;

    private static T Get<T>(JobInstance instance) where T : notnull => (T)instance.Services.GetService(typeof(T))!;
}
