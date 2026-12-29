using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Portaqor.TestKit.Tests;

/// <summary>The doubles for unit tests. The last test compares them with the real engine.</summary>
public sealed class EngineDoubleTests
{
    private static readonly string[] ViewerScopes = ["team", "private"];
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static EngineDouble Copying(Func<JobContext, CancellationToken, Task<Copied>> run, Action<PortaqorBuilder>? more = null, EngineDoubleOptions? options = null) => new(
        p =>
        {
            p.Job<None, Copied>("copy").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Input<Approval>("approval").Attempts(3)
                .Handle((context, _, cancel) => run(context, cancel));
            more?.Invoke(p);
        }, options);

    [Theory]
    [InlineData("read", "end")]
    [InlineData("end", "read")]
    [InlineData("both", "off")]
    [InlineData("both", "invalid")]
    [InlineData("both", "missing")]
    public async Task Conversation_controls_follow_the_current_options_of_each_key(string action, string key)
    {
        await using var engine = new EngineDouble(p =>
        {
            p.Scope("order").WithoutRecord("test").Allow(Rule.SignedIn()).Conversations<Note>(1, TimeSpan.FromMinutes(1), address => address.Key switch
            {
                "end" => new ConversationOptions { AllowServerEnd = true },
                "read" => new ConversationOptions { ResolveAuthors = true },
                "invalid" => new ConversationOptions { AllowServerEnd = true, ResolveAuthors = true, KeepAtMost = 2 },
                "missing" => null,
                _ => new ConversationOptions(),
            });
            p.Operation<None, None>("control").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, _, token) =>
            {
                var control = context.Live.Conversations;
                if (action is "read" or "both")
                    Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => control.AuthorsAsync("order", key, Guid.NewGuid(), token))).Code);
                if (action is "end" or "both")
                    Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => control.EndAsync("order", key, null, token))).Code);
                Assert.Empty(await control.AuthorsAsync("order", "read", Guid.NewGuid(), token));
                await control.EndAsync("order", "end", null, token);
                return None.Value;
            });
        });
        await engine.CallAsync<None>("control", cancellationToken: Cancel);
        var request = Assert.Single(engine.ConversationEnds);
        Assert.Equal("end", request.Address.Key);
        Assert.Null(request.Id);
    }

    [Fact]
    public async Task Sharing_a_record_check_allows_shared_state_but_no_Dataverse_changes_in_the_double()
    {
        await using var engine = new EngineDouble(p =>
        {
            p.Scope("orders").WithoutRecord("Typing status.").Allow(Rule.SignedIn());
            p.State<Note>("draft", "orders", TimeSpan.FromMinutes(5));
            p.Operation<CopyOrder, None>("typing").OnRecord("smp_order", input => input.OrderId, Privilege.Read | Privilege.Write)
                .SharesRecordCheck().Allow(Rule.Baseline()).Handle(async (context, input, token) =>
                {
                    Assert.Equal(input.OrderId, context.Record.Id);
                    var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Record.DeleteAsync(token));
                    Assert.Contains("SharesRecordCheck", refused.Message, StringComparison.Ordinal);
                    refused = await Assert.ThrowsAsync<InvalidOperationException>(() => context.AsApplication("test").GetTokenAsync(token));
                    Assert.Contains("SharesRecordCheck", refused.Message, StringComparison.Ordinal);
                    await context.State.SetAsync("draft", "all", "a", new Note("typing"), token);
                    return None.Value;
                });
        });
        var order = new RecordDouble("smp_order", Guid.NewGuid(), new Dictionary<string, object?>());
        await engine.CallAsync<None>("typing", new CopyOrder(order.Id), new CallDouble { Record = order }, Cancel);
        Assert.False(order.IsDeleted);
        Assert.Equal("typing", engine.State<Note>("draft", "all")["a"].Text);
    }

    [Fact]
    public async Task Conversation_ends_only_affect_the_target_rooms_on_the_call_site()
    {
        var (viewer, contact, id, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var authors = new Dictionary<Guid, Guid> { [viewer] = contact };
        var policy = new ConversationOptions { AllowServerEnd = true, ResolveAuthors = true };
        const string Partner = "Portaqor:Sites:partners";
        await using var engine = new EngineDouble(p =>
        {
            p.Scope("limited").WithoutRecord("test").OnSites("customers").Allow(Rule.SignedIn()).Conversations<Note>(1, TimeSpan.FromMinutes(1), policy);
            foreach (var name in new[] { "order", "invoice" })
                p.Scope(name).WithoutRecord("test").Allow(Rule.SignedIn()).Conversations<Note>(1, TimeSpan.FromMinutes(1), policy);
            foreach (var site in new[] { "customers", "partners" })
                p.Operation<None, None>(site).WithoutRecord("test").OnSites(site).Allow(Rule.SignedIn()).ReadOnly().Handle(async (context, _, token) =>
                {
                    var rooms = context.Live.Conversations;
                    if (site == "customers")
                    {
                        Assert.Empty(await rooms.AuthorsAsync("order", "a", id, token));
                        Assert.Empty(await rooms.AuthorsAsync("order", "a", other, token));
                    }
                    else
                    {
                        Assert.Equal(contact, (await rooms.AuthorsAsync("order", "a", id, token))[viewer]);
                        Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => rooms.AuthorsAsync("limited", "a", id, token))).Code);
                    }
                    Assert.Equal(contact, (await rooms.AuthorsAsync("order", "b", id, token))[viewer]);
                    Assert.Equal(contact, (await rooms.AuthorsAsync("invoice", "a", id, token))[viewer]);
                    return None.Value;
                });
            p.Operation<None, None>("end").WithoutRecord("test").OnSites("customers").Allow(Rule.SignedIn()).Handle(async (context, _, token) =>
            {
                var rooms = context.Live.Conversations;
                await rooms.EndAsync("order", "a", id, token);
                Assert.Equal(contact, (await rooms.AuthorsAsync("order", "a", id, token))[viewer]);
                return None.Value;
            });
            p.Operation<None, None>("all").WithoutRecord("test").OnSites("customers").Allow(Rule.SignedIn()).Handle(async (context, _, token) =>
            {
                var rooms = context.Live.Conversations;
                Assert.Empty(await rooms.AuthorsAsync("order", "a", id, token));
                Assert.Equal(contact, (await rooms.AuthorsAsync("order", "a", other, token))[viewer]);
                await rooms.EndAsync("order", "a", null, token);
                return None.Value;
            });
        }, new EngineDoubleOptions
        {
            Settings = new Dictionary<string, string?>
            {
                [$"{Partner}:Environment"] = "main",
                [$"{Partner}:WebsiteId"] = Guid.NewGuid().ToString("D"),
                [$"{Partner}:PermissionModel"] = "Standard",
                [$"{Partner}:Issuer"] = "partners.example.com",
                [$"{Partner}:Origin"] = "https://partners.example.com",
                [$"{Partner}:ClientId"] = "pages",
                [$"{Partner}:PublicKeys:0"] = "partners.pem",
            },
        });
        foreach (var site in new[] { "customers", "partners" })
        {
            engine.SetConversationAuthors("order", "a", id, authors, site);
            engine.SetConversationAuthors("order", "b", id, authors, site);
            engine.SetConversationAuthors("invoice", "a", id, authors, site);
        }

        engine.SetConversationAuthors("order", "a", other, authors);
        authors.Clear();
        await engine.CallAsync<None>("end", cancellationToken: Cancel);
        await engine.CallAsync<None>("all", cancellationToken: Cancel);
        foreach (var site in new[] { "customers", "partners" }) await engine.CallAsync<None>(site, cancellationToken: Cancel);
        var address = new ConversationAddress("main", "customers", "order", "a");
        Assert.Equal([(address, (Guid?)id), (address, null)], engine.ConversationEnds);
    }

    [Fact]
    public async Task Conversation_ends_only_commit_with_successful_work()
    {
        var id = Guid.NewGuid();
        var policy = new ConversationOptions { AllowServerEnd = true, ResolveAuthors = true, ResolveParticipants = true };
        await using var engine = Copying(async (context, token) =>
        {
            var rooms = context.Live.Conversations;
            await Assert.ThrowsAsync<IOException>(() => context.StepAsync<int>("discard", async (_, cancel) =>
            {
                await rooms.EndAsync("order", "a", id, cancel);
                throw new IOException();
            }, token));
            Assert.Single(await rooms.ParticipantsAsync("order", "a", id, token));
            Assert.Single(await rooms.AuthorsAsync("order", "a", id, token));
            await context.StepAsync("commit", (_, cancel) => rooms.EndAsync("order", "a", id, cancel), token);
            Assert.Empty(await rooms.ParticipantsAsync("order", "a", id, token));
            Assert.Empty(await rooms.AuthorsAsync("order", "a", id, token));
            return new Copied("done");
        }, p =>
        {
            p.Scope("order").WithoutRecord("test").Allow(Rule.SignedIn()).Conversations<Note>(1, TimeSpan.FromMinutes(1), policy);
            p.Scope("row").OnRecord("smp_order").Allow(Rule.SignedIn()).Conversations<Note>(1, TimeSpan.FromMinutes(1), policy);
            p.Operation<None, None>("read").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle(async (context, _, token) =>
            {
                var rooms = context.Live.Conversations;
                await Assert.ThrowsAsync<InvalidOperationException>(() => rooms.EndAsync("order", "a", id, token));
                Assert.Equal(ErrorCode.Invalid, (await Assert.ThrowsAsync<PortaqorException>(() => rooms.EndAsync("row", "a", id, token))).Code);
                return None.Value;
            });
            p.Operation<None, None>("fail").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, _, token) =>
            {
                var rooms = context.Live.Conversations;
                var cancelled = new CancellationToken(canceled: true);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rooms.EndAsync("order", "a", null, cancelled));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rooms.AuthorsAsync("order", "a", id, cancelled));
                await rooms.EndAsync("order", "a", null, token);
                throw new IOException();
            });
        });
        engine.SetConversationAuthors("order", "a", id, new Dictionary<Guid, Guid> { [Guid.NewGuid()] = Guid.NewGuid() });
        engine.SetConversationParticipants("order", "a", id, new Dictionary<Guid, Guid> { [Guid.NewGuid()] = Guid.NewGuid() });
        await engine.CallAsync<None>("read", cancellationToken: Cancel);
        await Assert.ThrowsAsync<IOException>(() => engine.CallAsync<None>("fail", cancellationToken: Cancel));
        Assert.Empty(engine.ConversationEnds);
        Assert.Equal(JobState.Succeeded, await engine.StartJob("copy").RunAsync(Cancel));
        Assert.Equal(id, Assert.Single(engine.ConversationEnds).Id);
    }

    [Fact]
    public async Task Viewer_roles_in_the_double_are_explicit_and_filtered_per_scope()
    {
        await using var engine = new EngineDouble(p =>
        {
            foreach (var name in ViewerScopes)
            {
                var scope = p.Scope(name).WithoutRecord("room").Allow(Rule.SignedIn()).TrackPresence(includeContactIds: true).Details<Note>();
                if (name == "team") scope.ViewerRoles("Manager", "Editor");
            }
            p.Operation<Note, Copied>("roles").WithoutRecord("room").Allow(Rule.SignedIn()).ReadOnly().Handle(async (context, input, token) =>
            {
                var viewer = Assert.Single((await context.Live.Presence.ViewersAsync<Note>(input.Text, "room", new(), token)).Items);
                return new Copied(string.Join(",", viewer.Roles));
            });
        });
        var viewer = new PresentContact<Note>(Guid.NewGuid(), engine.Now, new Note("Manager")) { Roles = ["Private", "Editor", "editor", "Editor"] };
        engine.SetViewers("team", "room", viewer);
        engine.SetViewers("private", "room", viewer);
        Assert.Equal("Editor", (await engine.CallAsync<Copied>("roles", new Note("team"), cancellationToken: Cancel))!.Name);
        Assert.Empty((await engine.CallAsync<Copied>("roles", new Note("private"), cancellationToken: Cancel))!.Name);
    }

    [Fact]
    public async Task A_registered_service_can_read_the_configuration_of_the_engine_double()
    {
        static void Register(PortaqorBuilder p)
        {
            p.Services.AddSingleton<ConfiguredLabel>();
            p.Operation<None, Copied>("configured").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle<ConfiguredOperation>();
        }

        await using var defaults = new EngineDouble(Register);
        Assert.Equal(new Copied("pages"), await defaults.CallAsync<Copied>("configured", cancellationToken: Cancel));

        var options = new EngineDoubleOptions { Settings = new Dictionary<string, string?> { ["Orders:Label"] = "mine" } };
        await using var engine = new EngineDouble(Register, options);
        Assert.Equal(new Copied("mine"), await engine.CallAsync<Copied>("configured", cancellationToken: Cancel));

        var custom = new ConfigurationBuilder().AddInMemoryCollection([new("Orders:Label", "override")]).Build();
        await using var replaced = new EngineDouble(Register, options with { Services = services => services.AddSingleton<IConfiguration>(custom) });
        Assert.Equal(new Copied("override"), await replaced.CallAsync<Copied>("configured", cancellationToken: Cancel));
    }

    private sealed class ConfiguredLabel(IConfiguration configuration)
    {
        public string Value => configuration["Orders:Label"] ?? configuration["Portaqor:Sites:customers:ClientId"]!;
    }

    private sealed class ConfiguredOperation(ConfiguredLabel label) : IHandler<OperationContext, None, Copied>
    {
        public Task<Copied> HandleAsync(OperationContext context, None input, CancellationToken cancellationToken) => Task.FromResult(new Copied(label.Value));
    }

    [Theory]
    [InlineData(WhenRunning.Reuse)]
    [InlineData(WhenRunning.RefuseDifferentInput)]
    [InlineData(WhenRunning.Refuse)]
    public async Task Duplicate_start_policies_cover_pending_inputs_and_uploaded_files(WhenRunning policy)
    {
        await using var engine = new EngineDouble(p =>
        {
            p.Job<Note, None>("send").WithoutRecord("test").Allow(Rule.SignedIn()).OneAtATime(_ => "same", policy)
                .Handle((_, _, _) => Task.FromResult(None.Value));
            p.Job<Note, None>("import").WithoutRecord("test").Allow(Rule.SignedIn()).OneAtATime(_ => "same", policy).AcceptsFile(1, ".txt")
                .Handle((_, _, _) => Task.FromResult(None.Value));
            p.Operation<None, None>("stage").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, _, token) =>
            {
                var id = await context.Jobs.StartAsync("send", new Note("a"), token);
                if (policy == WhenRunning.Reuse) Assert.Equal(id, await context.Jobs.StartAsync("send", new Note("b"), token));
                else Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => context.Jobs.StartAsync("send", new Note("b"), token))).Code);
                return None.Value;
            });
        });
        await engine.CallAsync<None>("stage", cancellationToken: Cancel);
        var first = Start("a", "foo.txt", "a");
        foreach (var (selection, name, content) in new[] { ("a", "foo.txt", "a"), ("b", "foo.txt", "a"), ("a", "bar.txt", "a"), ("a", "foo.txt", "b") })
        {
            if (policy == WhenRunning.Reuse || policy == WhenRunning.RefuseDifferentInput && (selection, name, content) == ("a", "foo.txt", "a"))
                Assert.Same(first, Start(selection, name, content));
            else Assert.Equal(ErrorCode.Conflict, Assert.Throws<PortaqorException>(() => Start(selection, name, content)).Code);
        }

        Assert.Equal(2, engine.Jobs.Count);
        JobDouble Start(string selection, string name, string content) =>
            engine.StartJob("import", new Note(selection), new CallDouble { File = new PageFile(name, System.Text.Encoding.UTF8.GetBytes(content)) });
    }

    [Fact]
    public async Task One_at_a_time_reuses_only_active_jobs_and_preserves_start_order()
    {
        await using var engine = new EngineDouble(p =>
        {
            p.Job<Note, None>("send").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().OneAtATime(note => note.Text)
                .Handle((_, _, _) => Task.FromResult(None.Value));
            p.Operation<Note, Guid>("start").WithoutRecord("test").Allow(Rule.SignedIn())
                .Handle((context, note, token) => context.Jobs.StartAsync("send", note, token));
        });
        var first = engine.StartJob("send", new Note("first"));
        var second = engine.StartJob("send", new Note("second"));
        var snapshot = engine.Jobs;
        Assert.Same(first, engine.StartJob("send", new Note("first")));
        Assert.Equal(second.Id, await engine.CallAsync<Guid>("start", new Note("second"), cancellationToken: Cancel));
        Assert.Equal(JobState.Succeeded, await first.RunAsync(Cancel));
        var third = engine.StartJob("send", new Note("first"));
        Assert.NotSame(first, third);
        Assert.Equal([first, second], snapshot);
        Assert.Equal([first, second, third], engine.Jobs);
    }

    [Fact]
    public async Task Progress_keeps_the_data_that_was_reported()
    {
        await using var engine = new EngineDouble(p => p.Job<None, None>("report").WithoutRecord("test").Allow(Rule.SignedIn())
            .Handle(async (context, _, token) =>
            {
                var ids = new[] { 1 };
                await context.ReportAsync(new JobProgress(30, new string('a', 499) + "📄", ids), token);
                ids[0] = 2;
                return None.Value;
            }));
        var job = engine.StartJob("report");
        Assert.Equal(JobState.Succeeded, await job.RunAsync(Cancel));
        var report = Assert.Single(job.Progress);
        Assert.Equal(new string('a', 499), report.Step);
        Assert.IsType<int[]>(report.Data)[0] = 3;
        Assert.Equal([1], Assert.IsType<int[]>(Assert.Single(job.Progress).Data));
    }

    [Fact]
    public async Task Progress_has_the_same_type_and_limits_as_in_a_worker()
    {
        await using var engine = new EngineDouble(p => p.Job<None, None>("report").WithoutRecord("test").Allow(Rule.SignedIn()).Progress<Copied>()
            .Handle(async (context, _, token) =>
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => context.ReportAsync(new JobProgress(20, Data: "wrong"), token));
                await Assert.ThrowsAsync<InvalidOperationException>(() => context.ReportAsync(new JobProgress(20, Data: new Copied(new string('x', 5000))), token));
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => context.ReportAsync(new JobProgress(101), token));
                await context.ReportAsync(new JobProgress(30, Data: new Copied("done")), token);
                return None.Value;
            }));
        var job = engine.StartJob("report");
        Assert.Equal(JobState.Succeeded, await job.RunAsync(Cancel));
        Assert.Equal(new Copied("done"), Assert.Single(job.Progress).Data);
    }

    [Fact]
    public async Task A_private_job_keeps_diagnostics_in_the_double_and_withholds_failure_data()
    {
        await using var engine = new EngineDouble(p => p.Job<Note, None>("copy").WithoutRecord("test").Allow(Rule.SignedIn())
            .FailureDisclosure(FailureDisclosure.CodeOnly).Handle((context, input, _) =>
            {
                if (input.Text == "fail") throw new PermanentJobException("private") { Reason = "closed" };
                context.PartlySucceeded([new ItemFailure(1, "private")]);
                return Task.FromResult(None.Value);
            }));
        var failed = engine.StartJob("copy", new Note("fail"));
        Assert.Equal(JobState.Failed, await failed.RunAsync(Cancel));
        Assert.Null(failed.Reason);
        Assert.IsType<PermanentJobException>(failed.Error);
        var partial = engine.StartJob("copy", new Note("partial"));
        Assert.Equal(JobState.PartlySucceeded, await partial.RunAsync(Cancel));
        Assert.Empty(partial.ItemFailures);
    }

    [Fact]
    public async Task A_step_result_that_is_no_JSON_fails()
    {
        await using var engine = Copying(async (context, cancel) =>
        {
            await context.StepAsync("read", (_, _) => Task.FromResult(new Circle()), cancel);
            return new Copied("never");
        });
        var job = engine.StartJob("copy");
        Assert.Equal(JobState.Queued, await job.RunAsync(Cancel));
        Assert.Contains("The result of the step 'read' cannot be stored as JSON", job.Error!.Message, StringComparison.Ordinal);
        Assert.Equal((1, 1), (job.Attempt, job.Failures));
        Assert.Empty(job.Steps);

        // The third failure is the last.
        await job.RunAsync(Cancel);
        Assert.Equal(JobState.Failed, await job.RunAsync(Cancel));
        Assert.Same(job.Error, Assert.Throws<PortaqorTestException>(() => job.Result<Copied>()).InnerException);
        await Assert.ThrowsAsync<PortaqorTestException>(() => job.RunAsync(Cancel));
    }

    [Fact]
    public async Task A_step_gives_what_its_JSON_says_and_no_more_than_64_KB()
    {
        await using var engine = Copying(async (context, cancel) =>
        {
            var lossy = await context.StepAsync("lossy", (_, _) => Task.FromResult(new Lossy { Kept = "a", Lost = "b" }), cancel);
            if (context.Attempt == 1) await context.StepAsync("large", (_, _) => Task.FromResult(new string('x', 70_000)), cancel);
            return new Copied($"{lossy.Kept}{lossy.Lost}");
        });
        var job = engine.StartJob("copy");
        await job.RunAsync(Cancel);
        Assert.Contains("At most 65536 are stored", job.Error!.Message, StringComparison.Ordinal);
        Assert.Equal(["lossy"], job.Steps);
        Assert.Equal(JobState.Succeeded, await job.RunAsync(Cancel));
        Assert.Equal("a", job.Result<Copied>()!.Name);
    }

    [Fact]
    public async Task A_repeated_step_name_fails_and_a_failed_step_frees_its_name()
    {
        await using var engine = Copying(async (context, cancel) =>
        {
            await Assert.ThrowsAsync<IOException>(() => context.StepAsync<int>("line", (_, _) => throw new IOException(), cancel));
            await context.StepAsync("line", (_, _) => Task.FromResult(1), cancel);
            await context.StepAsync("line", (_, _) => Task.FromResult(2), cancel);
            return new Copied("never");
        });
        var job = engine.StartJob("copy");
        await job.RunAsync(Cancel);
        Assert.Equal("The step 'line' was used twice. Include a number in a loop.", job.Error!.Message);
        Assert.Equal(1, job.StepResult<int>("line"));
    }

    [Fact]
    public async Task A_wait_ends_the_run_and_the_next_one_replays()
    {
        var trace = new List<string>();
        await using var engine = Copying(async (context, cancel) =>
        {
            trace.Add($"top {context.Attempt}");
            var lines = await context.StepAsync("lines", (_, _) =>
            {
                trace.Add("lines");
                return Task.FromResult(3);
            }, cancel);
            var answer = await context.WaitForAsync<Approval>("approval", TimeSpan.FromDays(1), cancel);
            trace.Add("after");
            return new Copied($"{lines} {answer.Value.Text} {answer.From.Name}");
        });
        var job = engine.StartJob("copy");
        Assert.Equal(JobState.Waiting, await job.RunAsync(Cancel));
        Assert.Null(job.Error);
        Assert.Equal(("approval", engine.Now.AddDays(1)), (job.WaitsFor, job.WaitsUntil));
        var early = await Assert.ThrowsAsync<PortaqorTestException>(() => job.RunAsync(Cancel));
        Assert.Contains("waits for the input 'approval'", early.Message, StringComparison.Ordinal);

        job.Answer("approval", new Approval("fine"), new Originator(OriginatorKind.System, null, "erp"));
        Assert.Equal(JobState.Succeeded, await job.RunAsync(Cancel));
        Assert.Equal("3 fine erp", job.Result<Copied>()!.Name);
        Assert.Equal(["top 1", "lines", "top 2", "after"], trace);
        Assert.Equal((2, 0), (job.Attempt, job.Failures));
        Assert.Equal(ErrorCode.Conflict, Assert.Throws<PortaqorException>(() => job.Answer("approval", new Approval("late"))).Code);
    }

    [Fact]
    public async Task A_caught_wait_still_ends_the_run()
    {
        var after = 0;
        await using var engine = Copying(async (context, cancel) =>
        {
            try
            {
                await context.WaitForAsync<Approval>("approval", TimeSpan.FromDays(1), cancel);
            }
            catch (Exception)
            {
                // A handler that catches everything.
            }

            await context.Live.BroadcastAsync(new Notice("too early"), cancel);
            after++;
            return new Copied("wrong");
        }, p => p.Broadcast<Notice>("notice"));
        var job = engine.StartJob("copy");
        Assert.Equal(JobState.Waiting, await job.RunAsync(Cancel));
        Assert.Equal((0, 0), (after, engine.Messages.Count));
    }

    [Fact]
    public async Task Deadlines_and_delays_follow_the_clock()
    {
        await using var engine = Copying(async (context, cancel) =>
        {
            var first = await context.TryWaitForAsync<Approval>("approval", TimeSpan.FromHours(1), cancel);
            await context.DelayAsync(TimeSpan.FromHours(1), cancel);
            await context.WaitForAsync<Approval>("approval", TimeSpan.FromHours(1), "second", cancel);
            return new Copied(first?.Value.Text ?? "nobody");
        });
        var job = engine.StartJob("copy");
        await job.RunAsync(Cancel);
        engine.Advance(TimeSpan.FromHours(1));
        Assert.Equal(JobState.Queued, job.State);

        // The first wait stays without an answer, and the delay is over only later.
        Assert.Equal(JobState.Queued, await job.RunAsync(Cancel));
        await Assert.ThrowsAsync<PortaqorTestException>(() => job.RunAsync(Cancel));
        engine.Advance(TimeSpan.FromHours(1));
        Assert.Equal(JobState.Waiting, await job.RunAsync(Cancel));
        engine.Advance(TimeSpan.FromHours(1));
        Assert.Equal((JobState.Failed, "input_deadline", 0), (job.State, job.Code, job.Failures));
    }

    [Fact]
    public async Task A_wait_or_a_start_inside_a_step_fails()
    {
        await using var engine = Copying(async (context, cancel) =>
        {
            if (context.Attempt == 1) await context.StepAsync("a", (_, token) => context.DelayAsync(TimeSpan.FromHours(1), token), cancel);
            await context.StepAsync("b", (_, token) => context.StartOnceAsync("c", (_, _) => Task.FromResult("x"), (_, _) => Task.FromResult<string?>(null), TimeSpan.Zero, token), cancel);
            return new Copied("never");
        });
        var job = engine.StartJob("copy");
        await job.RunAsync(Cancel);
        Assert.Equal("Wait outside a step.", job.Error!.Message);
        await job.RunAsync(Cancel);
        Assert.StartsWith("Start work outside a step.", job.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changing_the_message_after_a_send_cannot_change_what_the_page_received()
    {
        await using var engine = new EngineDouble(p =>
        {
            p.Broadcast<List<int>>("rows");
            p.Operation<Note, Copied>("send").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
            {
                var values = new List<int> { 1 };
                await context.Live.BroadcastAsync("rows", values, cancel);
                values.Add(2);
                return new Copied(input.Text);
            });
        });

        await engine.CallAsync<Copied>("send", new Note("send"), cancellationToken: Cancel);
        Assert.Equal([1], Assert.IsType<List<int>>(Assert.Single(engine.Messages).Message));
    }

    [Fact]
    public async Task Named_sends_expire_and_only_the_sender_can_withdraw_them_on_commit()
    {
        Guid sent = default;
        await using var engine = new EngineDouble(p =>
        {
            p.Broadcast<Notice>("one", includeVisitors: false).WithoutReplay().KeptFor(TimeSpan.FromSeconds(1)).Broadcast<Notice>("two");
            p.Operation<Note, Copied>("send").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
            {
                if (input.Text == "send")
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() => context.Live.BroadcastAsync(new Notice("ambiguous"), cancel));
                    await context.Live.BroadcastAsync("one", new Notice("short"), cancel);
                    sent = await context.Live.BroadcastAsync("two", new Notice("long"), cancel);
                }
                else
                {
                    await context.Live.WithdrawAsync(sent, cancel);
                    if (input.Text == "abort") throw new PortaqorException(ErrorCode.Conflict, "Aborted.");
                }

                return new Copied(input.Text);
            });
        });
        var sender = new CallDouble();
        await engine.CallAsync<Copied>("send", new Note("send"), sender, Cancel);
        Assert.Equal(["one", "two"], engine.Messages.Select(message => message.Name));
        Assert.Equal([SentTo.SignedIn, SentTo.Everybody], engine.Messages.Select(message => message.To));
        Assert.Equal([false, true], engine.Messages.Select(message => message.Replay));
        engine.Advance(TimeSpan.FromSeconds(1));
        await engine.CallAsync<Copied>("send", new Note("withdraw"), new CallDouble(), Cancel);
        await Assert.ThrowsAsync<PortaqorException>(() => engine.CallAsync<Copied>("send", new Note("abort"), sender, Cancel));
        Assert.Equal("two", Assert.Single(engine.Messages).Name);
        await engine.CallAsync<Copied>("send", new Note("withdraw"), sender, Cancel);
        Assert.Empty(engine.Messages);
    }

    [Fact]
    public async Task What_a_failed_operation_stores_is_not_visible()
    {
        var locks = 0;
        await using var engine = Copying((_, _) => Task.FromResult(new Copied("job")), p =>
        {
            p.Scope("orders").WithoutRecord("test").Allow(Rule.SignedIn());
            p.State<Note>("draft", "orders", TimeSpan.FromMinutes(5));
            p.Broadcast<Notice>("notice");
            p.Operation<Note, Copied>("save").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
            {
                await context.State.SetAsync("draft", "all", "a", input, cancel);
                // Only stored state can be read, as in the engine.
                var visible = (await context.State.GetAsync<Note>("draft", "all", cancel)).Count;
                await context.Live.BroadcastAsync(new Notice("saved"), cancel);
                await context.Jobs.StartAsync("copy", None.Value, cancel);
                if (await context.State.TrySetAsync("draft", "all", "lock", input, cancel)) locks++;
                if (input.Text == "bad") throw new PortaqorException(ErrorCode.Conflict, "Bad.");
                return new Copied($"{visible}");
            });
        });
        await Assert.ThrowsAsync<PortaqorException>(() => engine.CallAsync<Copied>("save", new Note("bad"), cancellationToken: Cancel));
        // Only the lock, which is taken at once.
        Assert.Equal(["lock"], engine.State<Note>("draft", "all").Keys);
        Assert.Equal((0, 0, 1), (engine.Messages.Count, engine.Jobs.Count, locks));

        Assert.Equal("1", (await engine.CallAsync<Copied>("save", new { text = "good" }, cancellationToken: Cancel))!.Name);
        Assert.Equal("good", engine.State<Note>("draft", "all")["a"].Text);
        Assert.Equal(new SentMessage(SentTo.Everybody, "notice", new Notice("saved")), Assert.Single(engine.Messages));
        // Somebody else holds the lock.
        Assert.Equal(1, locks);
        Assert.Equal(JobState.Succeeded, await Assert.Single(engine.Jobs).RunAsync(Cancel));

        engine.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty(engine.State<Note>("draft", "all"));
    }

    [Fact]
    public async Task What_a_failed_step_stores_is_not_visible()
    {
        await using var engine = Copying(async (context, cancel) =>
        {
            await context.Live.BroadcastAsync(new Notice($"outside {context.Attempt}"), cancel);
            await context.StepAsync("tell", async (_, token) =>
            {
                await context.Live.BroadcastAsync(new Notice($"inside {context.Attempt}"), token);
                if (context.Attempt == 1) throw new IOException("Once.");
            }, cancel);
            return new Copied("done");
        }, p => p.Broadcast<Notice>("notice"));
        var job = engine.StartJob("copy");
        await job.RunAsync(Cancel);
        await job.RunAsync(Cancel);
        Assert.Equal(["outside 1", "outside 2", "inside 2"], engine.Messages.Select(message => ((Notice)message.Message!).Text));
    }

    [Fact]
    public async Task A_lost_worker_leaves_its_finished_steps()
    {
        var trace = new List<string>();
        await using var engine = Copying(async (context, cancel) =>
        {
            foreach (var step in new[] { "copy-lines", "copy-totals" })
                await context.StepAsync(step, (_, _) => { trace.Add($"{step} {context.Attempt}"); return Task.FromResult(1); }, cancel);
            return new Copied($"attempt {context.Attempt}");
        });
        var job = engine.StartJob("copy");
        job.LoseWorkerAfter("copy-lines");
        Assert.Equal(JobState.Queued, await job.RunAsync(Cancel));
        Assert.Equal((1, "worker_lost"), (job.Failures, job.Code));
        Assert.Equal(JobState.Succeeded, await job.RunAsync(Cancel));
        Assert.Equal(["copy-lines 1", "copy-totals 2"], trace);
        Assert.Null(job.Code);
    }

    [Fact]
    public async Task A_slow_start_leaves_the_full_confirmation_period()
    {
        var probes = 0;
        EngineDouble? clock = null;
        await using var engine = Copying(async (context, cancel) =>
        {
            var id = await context.StartOnceAsync(
                "ship", (_, _) =>
                {
                    clock!.Advance(TimeSpan.FromSeconds(65));
                    throw new IOException("No answer.");
                }, (_, _) => Task.FromResult(++probes < 2 ? null : "S-1"), TimeSpan.FromSeconds(5), cancel);
            return new Copied(id);
        });
        clock = engine;
        var job = engine.StartJob("copy");
        Assert.Equal(JobState.Succeeded, await job.RunAsync(Cancel));
        Assert.Equal("S-1", job.Result<Copied>()!.Name);
        Assert.Equal(2, probes);
        Assert.Contains("ship/confirming", job.Steps);
    }

    [Fact]
    public async Task Work_in_another_system_starts_once_and_is_asked_for()
    {
        var (starts, asks) = (0, 0);
        await using var engine = Copying(async (context, cancel) =>
        {
            var id = await context.StartOnceAsync(
                "ship", (_, _) => { starts++; throw new IOException("No answer."); }, (_, _) => Task.FromResult(++asks < 3 ? null : "S-1"), TimeSpan.FromMinutes(1), cancel);
            var arrived = await context.PollAsync(
                "arrived", _ => Task.FromResult<int?>(context.Attempt < 3 ? null : 7), Backoff.Every(TimeSpan.FromMinutes(1)), TimeSpan.FromHours(1), cancel);
            return new Copied($"{id} {arrived} {context.CreatedAt:HH:mm}");
        });
        var job = engine.StartJob("copy");
        // The short pauses move the clock, a long one ends the run.
        Assert.Equal(JobState.Queued, await job.RunAsync(Cancel));
        Assert.Null(job.Error);
        Assert.Equal((1, 3), (starts, asks));
        for (var i = 0; i < 2; i++)
        {
            engine.Advance(TimeSpan.FromMinutes(1));
            await job.RunAsync(Cancel);
        }

        Assert.Equal("S-1 7 00:00", job.Result<Copied>()!.Name);
        Assert.Equal((1, 3), (starts, asks));
    }

    [Fact]
    public async Task A_lost_worker_can_use_up_the_last_attempt_of_an_end_handler()
    {
        await using var engine = new EngineDouble(p => p.Job<None, None>("ship").WithoutRecord("test").Allow(Rule.SignedIn())
            .EndAttempts(1).OnEnded((context, _, cancel) => context.StepAsync("release", (_, _) => Task.CompletedTask, cancel))
            .Handle((_, _, _) => Task.FromResult(None.Value)));
        var job = engine.StartJob("ship");
        Assert.Equal(JobState.Succeeded, await job.RunAsync(Cancel));
        job.EndWork!.LoseWorkerAfter("release");
        Assert.Equal(JobState.Failed, await job.EndWork.RunAsync(Cancel));
        Assert.Equal("worker_lost", job.EndWork.Code);
    }

    [Fact]
    public async Task The_double_uses_the_notice_policy_and_confirmation_pace_of_the_registration()
    {
        var starts = 0;
        var asks = 0;
        await using var engine = new EngineDouble(p => p.Job<Note, Copied>("ship").WithoutRecord("test").Allow(Rule.SignedIn())
            .NotifyStarter(new JobNoticeOptions { MessageName = "ship.failed", Outcomes = [JobEnd.Failed], IncludeReason = false })
            .OnEnded([JobEnd.Cancelled], (_, _, _) => throw new InvalidOperationException("Only cancelled jobs."))
            .Handle(async (context, _, cancel) =>
            {
                await context.StartOnceAsync<int>("send", (_, _) =>
                {
                    starts++;
                    throw new IOException("No response.");
                }, (_, _) => Task.FromResult<int?>(++asks == 1 ? null : 42), Backoff.Every(TimeSpan.FromMinutes(1)), TimeSpan.FromMinutes(2), cancel);
                throw new PermanentJobException("private") { Reason = "sensitive" };
            }));
        var job = engine.StartJob("ship", new { text = "x" }, new CallDouble { Originator = new Originator(OriginatorKind.Contact, Guid.NewGuid()) });
        Assert.Equal(JobState.Queued, await job.RunAsync(Cancel));
        engine.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(JobState.Failed, await job.RunAsync(Cancel));
        Assert.Equal((1, 2), (starts, asks));
        Assert.Equal(JobState.Succeeded, await job.EndWork!.RunAsync(Cancel));
        var told = Assert.Single(engine.Messages);
        Assert.Equal("ship.failed", told.Name);
        Assert.Equal(new JobEnded(job.Id, "ship", "failed", "failed", null, null), told.Message);
    }

    [Fact]
    public async Task Work_that_nobody_can_confirm_ends_the_job_and_its_end_handler_knows()
    {
        var ended = new List<string>();
        await using var engine = new EngineDouble(p =>
        {
            p.Job<Note, Copied>("ship").WithoutRecord("test").Allow(Rule.SignedIn()).NotifyStarter()
                .OnEnded(async (context, input, cancel) =>
                {
                    Assert.True(context.TryGetStep<string>("prepare", out var prepared));
                    await context.StepAsync("undo", (_, _) => Task.FromResult(1), cancel);
                    ended.Add($"{context.Outcome} {context.Code} {input.Text} {prepared} {context.MayHaveStarted("send")} {context.StartedBy.Kind} {context.Originator.Name}");
                })
                .Handle(async (context, _, cancel) =>
                {
                    await context.StepAsync("prepare", (_, _) => Task.FromResult("P-1"), cancel);
                    await context.StartOnceAsync<string>("send", (_, _) => throw new IOException("No answer."), (_, _) => Task.FromResult<string?>(null), TimeSpan.FromSeconds(5), cancel);
                    return new Copied("never");
                });
        });
        var contact = Guid.NewGuid();
        var job = engine.StartJob("ship", new { text = "x" }, new CallDouble { Originator = new Originator(OriginatorKind.Contact, contact) });
        Assert.Equal(JobState.Failed, await job.RunAsync(Cancel));
        Assert.Equal("outcome_unknown", job.Code);
        job.EndWork!.LoseWorkerAfter("portaqor/notice");
        await job.EndWork.RunAsync(Cancel);
        Assert.Equal(JobState.Succeeded, await job.EndWork.RunAsync(Cancel));
        Assert.Equal(["Failed outcome_unknown x P-1 True Contact ended"], ended);
        var told = Assert.Single(engine.Messages);
        Assert.Equal((contact, new JobEnded(job.Id, "ship", "failed", "outcome_unknown", null, null)), (told.ContactId, told.Message));
        Assert.Null(job.EndWork.EndWork);
    }

    [Fact]
    public async Task A_service_that_was_not_reached_can_be_started_again()
    {
        var answers = new Queue<Func<HttpResponseMessage>>(
        [
            () => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"),
            () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("S-2") },
        ]);
        await using var engine = Copying(
            async (context, cancel) => new Copied(await context.StartOnceAsync(
                "ship", async (step, token) =>
                {
                    using var answer = await context.Service("erp").PostAsync("shipments", new StringContent(step.IdempotencyKey), token);
                    return await answer.Content.ReadAsStringAsync(token);
                }, (_, _) => throw new InvalidOperationException("Nothing to confirm."), TimeSpan.FromSeconds(5), cancel)),
            p => p.Service("erp", ServiceSignIn.None()),
            new EngineDoubleOptions
            {
                Settings = new Dictionary<string, string?> { ["Portaqor:Services:erp:Url"] = "https://erp.example.com/api/" },
                Service = _ => new Answers(answers),
            });
        var job = engine.StartJob("copy");
        // An outage is no failure of the job.
        Assert.Equal((JobState.Queued, 0), (await job.RunAsync(Cancel), job.Failures));
        Assert.Equal(ErrorCode.Unavailable, Assert.IsType<PortaqorException>(job.Error).Code);
        Assert.Equal(JobState.Succeeded, await job.RunAsync(Cancel));
        Assert.Equal("S-2", job.Result<Copied>()!.Name);
    }

    [Fact]
    public async Task A_job_can_be_cancelled_between_runs_and_by_its_own_handler()
    {
        await using var engine = Copying(async (context, cancel) =>
        {
            await context.Jobs.CancelAsync(context.JobId, cancel);
            await Task.Delay(Timeout.Infinite, cancel);
            return new Copied("never");
        });
        var first = engine.StartJob("copy");
        first.Cancel();
        Assert.Equal(JobState.Cancelled, first.State);
        Assert.Equal(JobState.Cancelled, await engine.StartJob("copy").RunAsync(Cancel));
    }

    [Fact]
    public async Task A_handler_gets_its_record_file_services_and_presence()
    {
        var order = new RecordDouble("smp_order", Guid.NewGuid(), new Dictionary<string, object?> { ["smp_name"] = "O-1" });
        await using var engine = new EngineDouble(
            p =>
            {
                p.Scope("order").OnRecord("smp_order").Allow(Rule.SignedIn()).TrackPresence();
                p.Operation<CopyOrder, Copied>("read").OnRecord("smp_order", input => input.OrderId, Privilege.Write).Allow(Rule.Roles("Clerk")).Reads("smp_name").Writes("smp_name")
                    .AcceptsFile(1, ".txt").Handle<OrderReader>();
            },
            new EngineDoubleOptions { Services = services => services.AddSingleton(new Greeting("hello")) });
        engine.SetViewers("order", order.Id, Guid.NewGuid(), Guid.NewGuid());
        var call = new CallDouble { Record = order, Roles = ["Clerk"], File = new PageFile("a.txt", "text"u8.ToArray()) };
        Assert.Equal("O-1 text Clerk 2 hello", (await engine.CallAsync<Copied>("read", new CopyOrder(order.Id), call, Cancel))!.Name);
        Assert.Equal("O-2", order["smp_name"]);
        var missing = await Assert.ThrowsAsync<PortaqorTestException>(() => engine.CallAsync<Copied>("read", new CopyOrder(order.Id), call with { Record = null }, Cancel));
        Assert.Contains("CallDouble.Record", missing.Message, StringComparison.Ordinal);
    }

    private static void RegisterOrders(PortaqorBuilder p)
    {
        p.Operation<CopyOrder, Copied>("save").WithoutRecord("test").Allow(Rule.SignedIn()).Exclusive("order", input => input.OrderId)
            .Handle(async (context, input, cancel) =>
            {
                await context.Jobs.StartAsync("finish", input, cancel);
                return new Copied("saved");
            });
        p.Operation<CopyOrder, Copied>("fail").WithoutRecord("test").Allow(Rule.SignedIn()).Exclusive("order", input => input.OrderId)
            .Handle(async (context, input, cancel) =>
            {
                await context.Jobs.StartAsync("finish", input, cancel);
                throw new IOException("The other system says no.");
            });
        p.Operation<CopyOrder, Copied>("wait").WithoutRecord("test").Allow(Rule.SignedIn()).Exclusive("order", input => input.OrderId, WhenBusy.Queue)
            .Handle((_, _, _) => Task.FromResult(new Copied("waited")));
        p.Operation<CopyOrder, Copied>("twice").WithoutRecord("test").Allow(Rule.SignedIn())
            .Handle(async (context, input, cancel) =>
            {
                await context.Jobs.StartAsync("finish", input, cancel);
                var refusal = await Assert.ThrowsAsync<PortaqorException>(() => context.Jobs.StartAsync("finish", input, cancel));
                return new Copied(refusal.Reason!);
            });
        p.Job<CopyOrder, Copied>("finish").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Input<Approval>("approval").Exclusive("order", input => input.OrderId)
            .Handle(async (context, _, cancel) =>
            {
                var approval = await context.WaitForAsync<Approval>("approval", TimeSpan.FromMinutes(1), cancel);
                return new Copied(approval.Value.Text);
            });
        p.Job<CopyOrder, Copied>("print").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Exclusive("order", input => input.OrderId, WhenBusy.Queue)
            .Handle((_, _, _) => Task.FromResult(new Copied("printed")));
    }

    private static async Task BusyAsync(Func<Task> work)
    {
        var refusal = await Assert.ThrowsAsync<PortaqorException>(work);
        Assert.Equal((ErrorCode.Conflict, "busy"), (refusal.Code, refusal.Reason));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lock_can_be_released_for_selected_inputs_and_kept_by_cleanup(bool releaseBeforeEnd)
    {
        await using var engine = new EngineDouble(p =>
        {
            RegisterOrders(p);
            var job = p.Job<CopyOrder, Copied>("upload").WithoutRecord("test").Allow(Rule.SignedIn())
                .Exclusive("order", input => input.OrderId, WhenBusy.Queue).Input<Approval>("select").Input<Approval>("go")
                .ReleaseLockWhileWaiting("select").OnEnded((context, _, _) => context.Attempt == 1 ? throw new IOException("Retry.") : Task.CompletedTask);
            if (releaseBeforeEnd) job.ReleaseLockBeforeEndHandler();
            job.Handle(async (context, _, token) =>
            {
                await context.WaitForAsync<Approval>("select", TimeSpan.FromHours(20), token);
                return new Copied((await context.WaitForAsync<Approval>("go", TimeSpan.FromHours(1), token)).Value.Text);
            });
        });
        var order = new CopyOrder(Guid.NewGuid());
        var upload = engine.StartJob("upload", order);
        Assert.Equal(JobState.Waiting, await upload.RunAsync(Cancel));
        var other = engine.StartJob("finish", order);
        upload.Answer("select", new Approval("one"));
        await Assert.ThrowsAsync<PortaqorTestException>(() => upload.RunAsync(Cancel));
        other.Cancel();
        Assert.Equal(JobState.Waiting, await upload.RunAsync(Cancel));
        await BusyAsync(() => Task.FromResult(engine.StartJob("finish", order)));
        upload.Answer("go", new Approval("yes"));
        Assert.Equal(JobState.Succeeded, await upload.RunAsync(Cancel));
        var print = engine.StartJob("print", order);
        if (!releaseBeforeEnd) await Assert.ThrowsAsync<PortaqorTestException>(() => print.RunAsync(Cancel));
        Assert.Equal(JobState.Queued, await upload.EndWork!.RunAsync(Cancel));
        if (!releaseBeforeEnd) await Assert.ThrowsAsync<PortaqorTestException>(() => print.RunAsync(Cancel));
        else Assert.Equal(JobState.Succeeded, await print.RunAsync(Cancel));
        Assert.Equal(JobState.Succeeded, await upload.EndWork.RunAsync(Cancel));
        if (!releaseBeforeEnd) Assert.Equal(JobState.Succeeded, await print.RunAsync(Cancel));
    }

    [Fact]
    public async Task A_lock_refuses_or_queues_other_work_until_its_job_has_ended()
    {
        await using var engine = new EngineDouble(RegisterOrders);
        var order = new CopyOrder(Guid.NewGuid());
        var finish = engine.StartJob("finish", order);
        // From its start, also before it runs.
        await BusyAsync(() => engine.CallAsync<Copied>("save", order, cancellationToken: Cancel));
        await BusyAsync(() => engine.CallAsync<Copied>("twice", order, cancellationToken: Cancel));
        await BusyAsync(() => Task.FromResult(engine.StartJob("finish", order)));
        Assert.Single(engine.Jobs);
        var print = engine.StartJob("print", order);
        await finish.RunAsync(Cancel);
        var waits = await Assert.ThrowsAsync<PortaqorTestException>(() => print.RunAsync(Cancel));
        Assert.Contains("The job print waits for the lock 'order' of Exclusive, held by the job finish, which is Waiting.", waits.Message, StringComparison.Ordinal);
        Assert.Equal((JobState.Queued, 0), (print.State, print.Attempt));
        // Another order is free.
        Assert.Equal(JobState.Succeeded, await engine.StartJob("print", new CopyOrder(Guid.NewGuid())).RunAsync(Cancel));

        finish.Answer("approval", new Approval("fine"));
        await finish.RunAsync(Cancel);
        Assert.Equal(JobState.Succeeded, await print.RunAsync(Cancel));
        Assert.Equal("saved", (await engine.CallAsync<Copied>("save", order, cancellationToken: Cancel))!.Name);

        // Every end frees it.
        engine.Jobs[^1].Cancel();
        Assert.Equal("busy", (await engine.CallAsync<Copied>("twice", order, cancellationToken: Cancel))!.Name);
        Assert.Equal("finish", engine.Jobs[^1].Name);
    }

    [Fact]
    public async Task An_operation_hands_its_lock_over_or_frees_it()
    {
        await using var engine = new EngineDouble(RegisterOrders);
        var order = new CopyOrder(Guid.NewGuid());
        await Assert.ThrowsAsync<IOException>(() => engine.CallAsync<Copied>("fail", order, cancellationToken: Cancel));
        Assert.Empty(engine.Jobs);
        await engine.CallAsync<Copied>("save", order, cancellationToken: Cancel);
        await BusyAsync(() => engine.CallAsync<Copied>("save", order, cancellationToken: Cancel));

        // It waits for half of its time limit. The job is still waiting for its answer then.
        var before = engine.Now;
        await BusyAsync(() => engine.CallAsync<Copied>("wait", order, cancellationToken: Cancel));
        Assert.True(engine.Now > before);
        await engine.Jobs[0].RunAsync(Cancel);
        engine.Advance(engine.Jobs[0].WaitsUntil!.Value - engine.Now - TimeSpan.FromSeconds(1));
        // Now the deadline of the job passes in that time.
        Assert.Equal("waited", (await engine.CallAsync<Copied>("wait", order, cancellationToken: Cancel))!.Name);
        Assert.Equal("input_deadline", engine.Jobs[0].Code);
    }

    [Fact]
    public async Task Work_that_loses_its_lock_to_other_work_stores_nothing()
    {
        var first = new CopyOrder(Guid.NewGuid());
        EngineDouble? other = null;
        await using var engine = new EngineDouble(p =>
        {
            RegisterOrders(p);
            p.Operation<CopyOrder, None>("late").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
            {
                await context.Jobs.StartAsync("finish", first, cancel);
                await context.Jobs.StartAsync("finish", input, cancel);
                other!.StartJob("finish", input);
                return None.Value;
            });
        });
        other = engine;
        await BusyAsync(() => engine.CallAsync<None>("late", new CopyOrder(Guid.NewGuid()), cancellationToken: Cancel));
        Assert.Single(engine.Jobs);
        // The other lock of the same work is free again.
        engine.StartJob("finish", first);
    }

    [Fact]
    public async Task After_the_cancel_point_nobody_can_cancel()
    {
        JobDouble? running = null;
        await using var engine = Copying(async (context, cancel) =>
        {
            Assert.True(running!.CanCancel);
            await Assert.ThrowsAsync<IOException>(() => context.StepAsync<int>("send", async (_, token) =>
            {
                await context.DisallowCancelAsync(token);
                throw new IOException();
            }, cancel));
            if (context.Attempt == 1) throw new IOException();
            await context.DisallowCancelAsync(cancel);
            return new Copied("sent");
        }, p => p.Operation<CopyOrder, None>("stop").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
        {
            await context.Jobs.CancelAsync(input.OrderId, cancel);
            return None.Value;
        }));
        running = engine.StartJob("copy");
        Assert.True(running.CanCancel);
        await running.RunAsync(Cancel);

        // Between two attempts as well.
        Assert.Equal((JobState.Queued, false), (running.State, running.CanCancel));
        var refusal = Assert.Throws<PortaqorException>(running.Cancel);
        Assert.Equal((ErrorCode.Conflict, "too_late"), (refusal.Code, refusal.Reason));
        refusal = await Assert.ThrowsAsync<PortaqorException>(() => engine.CallAsync<None>("stop", new CopyOrder(running.Id), cancellationToken: Cancel));
        Assert.Equal((ErrorCode.Conflict, "too_late"), (refusal.Code, refusal.Reason));
    }

    [Fact]
    public async Task A_cancellation_before_the_cancel_point_wins()
    {
        JobDouble? running = null;
        var isSent = false;
        await using var engine = Copying(async (context, _) =>
        {
            running!.Cancel();
            Assert.False(running.CanCancel);
            await context.DisallowCancelAsync(CancellationToken.None);
            isSent = true;
            return new Copied("never");
        });
        running = engine.StartJob("copy");
        Assert.Equal(JobState.Cancelled, await running.RunAsync(Cancel));
        Assert.False(isSent);
        // A job that has ended is no error.
        running.Cancel();
        Assert.False(running.CanCancel);
    }

    /// <summary>The same calls to both, and what a page would see of each.</summary>
    [Fact]
    public async Task The_double_refuses_what_the_engine_refuses()
    {
        var order = new CopyOrder(Guid.NewGuid());
        await using var env = await PortaqorTestHost.StartAsync(Register, null, Cancel);
        var page = env.PageClient(env.Dataverse.Contact("Ada"));
        var real = new List<string>();
        var sent = await page.StartJobAsync("send", order, Cancel);
        real.Add($"can {await sent.CanCancelAsync(Cancel)}");
        await sent.WaitAsync(JobState.Waiting, Cancel);
        real.Add($"can {await sent.CanCancelAsync(Cancel)}");
        real.Add(await SeenAsync(() => sent.CancelAsync(Cancel)));
        real.Add(await SeenAsync(() => page.StartJobAsync("finish", order, Cancel)));
        real.Add(await SeenAsync(() => page.CallAsync<Copied>("save", order, Cancel)));
        var printed = await page.StartJobAsync("print", order, Cancel);
        real.Add((await printed.ReadAsync(Cancel)).GetProperty("state").GetString()!);
        await sent.SendAsync("approval", new Approval("fine"), Cancel);
        real.Add((await sent.ResultAsync<Copied>(Cancel)).Name);
        real.Add((await printed.ResultAsync<Copied>(Cancel)).Name);
        real.Add($"can {await sent.CanCancelAsync(Cancel)}");
        real.Add(await SeenAsync(() => page.CallAsync<Copied>("save", order, Cancel)));
        real.Add(await SeenAsync(() => page.CallAsync<Copied>("save", order, Cancel)));

        await using var engine = new EngineDouble(Register);
        var imitated = new List<string>();
        var job = engine.StartJob("send", order);
        imitated.Add($"can {job.CanCancel}");
        await job.RunAsync(Cancel);
        engine.Advance(TimeSpan.FromSeconds(1));
        await job.RunAsync(Cancel);
        imitated.Add($"can {job.CanCancel}");
        imitated.Add(await SeenAsync(() => Task.Run(job.Cancel)));
        imitated.Add(await SeenAsync(() => Task.Run(() => engine.StartJob("finish", order))));
        imitated.Add(await SeenAsync(() => engine.CallAsync<Copied>("save", order, cancellationToken: Cancel)));
        var print = engine.StartJob("print", order);
        await Assert.ThrowsAsync<PortaqorTestException>(() => print.RunAsync(Cancel));
        imitated.Add(JsonNamingPolicy.SnakeCaseLower.ConvertName($"{print.State}"));
        job.Answer("approval", new Approval("fine"));
        await job.RunAsync(Cancel);
        imitated.Add(job.Result<Copied>()!.Name);
        await print.RunAsync(Cancel);
        imitated.Add(print.Result<Copied>()!.Name);
        imitated.Add($"can {job.CanCancel}");
        imitated.Add(await SeenAsync(() => engine.CallAsync<Copied>("save", order, cancellationToken: Cancel)));
        imitated.Add(await SeenAsync(() => engine.CallAsync<Copied>("save", order, cancellationToken: Cancel)));

        Assert.Equal(real, imitated);
        Assert.Equal(["can True", "can False", "conflict too_late", "conflict busy", "conflict busy", "queued", "fine", "printed", "can False", "done", "conflict busy"], real);

        static void Register(PortaqorBuilder p)
        {
            RegisterOrders(p);
            // The page asks for the first time while it still can be cancelled.
            p.Job<CopyOrder, Copied>("send").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Input<Approval>("approval").Exclusive("order", input => input.OrderId)
                .Handle(async (context, _, cancel) =>
                {
                    await context.DelayAsync(TimeSpan.FromSeconds(1), cancel);
                    await context.DisallowCancelAsync(cancel);
                    return new Copied((await context.WaitForAsync<Approval>("approval", TimeSpan.FromHours(1), cancel)).Value.Text);
                });
        }

        static async Task<string> SeenAsync(Func<Task> call)
        {
            try
            {
                await call();
                return "done";
            }
            catch (PageException exception)
            {
                return $"{exception.Code} {exception.Problem.GetProperty("reason").GetString()}";
            }
            catch (PortaqorException exception)
            {
                return $"{JsonNamingPolicy.SnakeCaseLower.ConvertName($"{exception.Code}")} {exception.Reason}";
            }
        }
    }

    /// <summary>One handler with everything that the double imitates, in both. A difference is a fault of the double.</summary>
    [Fact]
    public async Task The_double_does_what_the_engine_does()
    {
        var real = new ConcurrentQueue<string>();
        var end = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var env = await PortaqorTestHost.StartAsync(p => Register(p, real, end), null, Cancel);
        var page = env.PageClient(env.Dataverse.Contact("Ada"));
        env.LoseWorkerAfter("lines");
        var started = await page.StartJobAsync("mixed", new Note("x"), Cancel);
        await started.WaitAsync(JobState.Waiting, Cancel);
        await started.SendAsync("approval", new Approval("fine"), Cancel);
        var realResult = await started.ResultAsync<Copied>(Cancel);
        var realEnd = await end.Task.WaitAsync(TimeSpan.FromSeconds(30), Cancel);

        var imitated = new ConcurrentQueue<string>();
        end = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = new EngineDouble(p => Register(p, imitated, end));
        var job = engine.StartJob("mixed", new Note("x"));
        job.LoseWorkerAfter("lines");
        while (!job.HasEnded)
        {
            if (await job.RunAsync(Cancel) is JobState.Waiting) job.Answer("approval", new Approval("fine"));
            else if (job.WaitsUntil is { } until && !job.HasEnded) engine.Advance(until - engine.Now);
        }

        await job.EndWork!.RunAsync(Cancel);
        Assert.Equal(realResult, job.Result<Copied>());
        Assert.Equal(realEnd, await end.Task);
        Assert.Equal(real, imitated);

        static void Register(PortaqorBuilder p, ConcurrentQueue<string> trace, TaskCompletionSource<string> end)
        {
            p.Scope("notes").WithoutRecord("test").Allow(Rule.SignedIn());
            p.State<Note>("draft", "notes", TimeSpan.FromMinutes(5));
            p.Job<Note, Copied>("mixed").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Input<Approval>("approval")
                .OnEnded((context, input, _) =>
                {
                    context.TryGetStep<int>("lines", out var lines);
                    end.TrySetResult($"{context.Outcome} {input.Text} {lines} {context.MayHaveStarted("ship")} {context.StartedBy.Kind} {context.Originator}");
                    return Task.CompletedTask;
                })
                .Handle(async (context, input, cancel) =>
                {
                    trace.Enqueue($"top {context.Attempt} {context.StepId("lines") == context.StepId("lines")}");
                    var lines = await context.StepAsync("lines", async (step, token) =>
                    {
                        await context.State.SetAsync("draft", "all", "a", input, token);
                        trace.Enqueue($"lines, stored {(await context.State.GetAsync<Note>("draft", "all", token)).Count}, key {step.IdempotencyKey == $"{context.JobId:D}/lines"}");
                        return 3;
                    }, cancel);
                    trace.Enqueue($"stored {(await context.State.GetAsync<Note>("draft", "all", cancel)).Count}");
                    try
                    {
                        await context.StepAsync("lines", (_, _) => Task.FromResult(4), cancel);
                    }
                    catch (InvalidOperationException exception)
                    {
                        trace.Enqueue(exception.Message);
                    }

                    var asked = 0;
                    var id = await context.StartOnceAsync("ship", (_, _) =>
                    {
                        trace.Enqueue("ship");
                        throw new IOException();
                    }, (_, _) =>
                    {
                        trace.Enqueue("confirm");
                        return Task.FromResult(++asked < 2 ? null : "S-1");
                    }, TimeSpan.FromSeconds(20), cancel);
                    await context.DelayAsync(TimeSpan.FromMilliseconds(50), cancel);
                    var nobody = await context.TryWaitForAsync<Approval>("approval", TimeSpan.FromHours(1), cancel);
                    trace.Enqueue($"answer {nobody?.Value.Text} from {nobody?.From.Kind}");
                    return new Copied($"{lines} {id} {nobody?.Value.Text}");
                });
        }
    }

    [Fact]
    public async Task The_double_excludes_inactive_contacts_unless_requested()
    {
        var id = Guid.NewGuid();
        foreach (var include in new bool?[] { null, false, true })
        {
            await using var engine = new EngineDouble(p =>
            {
                if (include is { } chosen) p.ContactCards(new ContactCardOptions { IncludeInactive = chosen }, "fullname");
                else p.ContactCards("fullname");
                p.Operation<None, Note>("people").WithoutRecord("The test reads a directory.").Allow(Rule.SignedIn()).ReadOnly()
                    .Handle(async (context, _, cancel) => new Note((await context.Contacts.DescribeAsync([id], cancel)).ContainsKey(id) ? "here" : "missing"));
            });
            var values = new Dictionary<string, object?> { ["fullname"] = "Ada" };
            engine.SetContact(id, values);
            Assert.Equal("here", (await engine.CallAsync<Note>("people", cancellationToken: Cancel))!.Text);
            engine.SetContact(id, values, active: false);
            Assert.Equal(include == true ? "here" : "missing", (await engine.CallAsync<Note>("people", cancellationToken: Cancel))!.Text);
        }
    }

    [Fact]
    public async Task The_double_keeps_lists_names_contacts_and_shows_details_as_the_engine_does()
    {
        await using var env = await PortaqorTestHost.StartAsync(Register, null, Cancel);
        var ada = env.Dataverse.Contact("Ada");
        var page = env.PageClient(ada);
        await using var live = await page.FollowAsync("form", "all", Cancel);
        await live.SetPresenceAsync(new Note("typing"), Cancel);
        var refused = await Assert.ThrowsAsync<PageException>(() => live.SetPresenceAsync(new { Text = 1 }, Cancel));
        Assert.Equal("invalid", refused.Code);
        var real = new List<string>();
        foreach (var text in new[] { "a", "b", "c" }) real.Add($"{(await page.CallAsync<Copied>("note", new Seen(text, ada), Cancel)).Name} | {(await page.CallAsync<Copied>("last", null, Cancel)).Name}");

        await using var engine = new EngineDouble(Register);
        engine.SetContact(ada, new Dictionary<string, object?> { ["fullname"] = "Ada" });
        engine.SetViewers("form", "all", new PresentContact<Note>(ada, engine.Now, new Note("typing")));
        var imitated = new List<string>();
        foreach (var text in new[] { "a", "b", "c" }) imitated.Add($"{(await engine.CallAsync<Copied>("note", new Seen(text, ada), cancellationToken: Cancel))!.Name} | {(await engine.CallAsync<Copied>("last", cancellationToken: Cancel))!.Name}");

        Assert.Equal(real, imitated);
        Assert.Equal(["1 | Ada typing | 1 names | a", "2 | Ada typing | 1 names | a b", "none | Ada typing | 1 names | b c"], real);

        // The size of a list, the name of an entry and the columns are checked as well.
        Assert.Throws<InvalidOperationException>(() => engine.SetContact(ada, new Dictionary<string, object?> { ["emailaddress1"] = "ada@example.com" }));
        Assert.Throws<InvalidOperationException>(() => engine.SetViewers("form", "all", new PresentContact<Notice>(ada, engine.Now, null)));
        engine.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty(engine.State<Note>("last", "all"));

        static void Register(PortaqorBuilder p)
        {
            p.ContactCards("fullname");
            p.Scope("form").WithoutRecord("test").Allow(Rule.SignedIn()).TrackPresence(includeContactIds: true).Details<Note>();
            p.State<Note>("last", "form", TimeSpan.FromMinutes(5));
            p.State<Counter>("count", "form", TimeSpan.FromMinutes(5));
            p.Operation<Seen, Copied>("note").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
            {
                var viewer = Assert.Single((await context.Live.Presence.ViewersAsync<Note>("form", "all", new PageRequest(Size: 10), cancel)).Items);
                var cards = await context.Contacts.DescribeAsync([viewer.ContactId, viewer.ContactId, Guid.NewGuid()], cancel);
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => context.State.AppendAsync("last", "all", new Note(input.Text), 0, cancel));
                await context.State.AppendAsync("last", "all", new Note(input.Text), 2, cancel);
                // The third call removes it.
                var count = await context.State.UpdateAsync<Counter>("count", "all", "calls", old => old is { Value: 2 } ? null : new Counter((old?.Value ?? 0) + 1), cancel);
                return new Copied($"{count?.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"} | {cards[input.Contact].Get<string>("fullname")} {viewer.Details?.Text} | {cards.Count} names");
            });
            p.Operation<None, Copied>("last").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle(async (context, _, cancel) =>
                new Copied(string.Join(' ', (await context.State.GetAsync<Note>("last", "all", cancel)).OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => entry.Value.Text))));
        }
    }

    [Fact]
    public async Task Private_state_in_the_double_is_visible_only_to_named_viewers_and_ends_on_departure()
    {
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        var author = new CallDouble { Originator = new Originator(OriginatorKind.Contact, ada) };
        var recipient = new CallDouble { Originator = new Originator(OriginatorKind.Contact, ben) };
        await using var engine = new EngineDouble(p =>
        {
            p.Scope("order").WithoutRecord("test").Allow(Rule.SignedIn()).TrackPresence(includeContactIds: true).Details<Note>();
            p.State<Note>("phone", "order", durable: false).EndsWithPresence();
            p.Operation<None, None>("write").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, _, cancel) =>
            {
                var viewers = await context.Live.Presence.ViewersAsync<Note>("order", "a", new(), cancel);
                var other = viewers.Items.Single(item => item.ContactId == ben);
                var audience = await context.Live.Presence.AudienceAsync("order", "a", [other.Ref], cancel);
                await context.State.SetAsync("phone", "a", "one", new Note("here"), audience, cancel);
                return None.Value;
            });
            p.Operation<None, Copied>("read").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle(async (context, _, cancel) =>
                new Copied((await context.State.GetAsync<Note>("phone", "a", cancel)).Values.SingleOrDefault()?.Text ?? "none"));
        });
        engine.SetViewers("order", "a", ada, ben);
        await engine.CallAsync<None>("write", null, author, Cancel);
        Assert.Equal("none", (await engine.CallAsync<Copied>("read", null, author, Cancel))!.Name);
        Assert.Equal("here", (await engine.CallAsync<Copied>("read", null, recipient, Cancel))!.Name);
        engine.SetViewers("order", "a", ben);
        engine.SetViewers("order", "a", ada, ben);
        Assert.Empty(engine.State<Note>("phone", "a"));
    }

    [Fact]
    public async Task A_new_viewer_list_ends_only_the_entries_of_departed_visits_on_that_key()
    {
        await using var engine = new EngineDouble(p =>
        {
            p.Scope("order").WithoutRecord("test").Allow(Rule.SignedIn()).TrackPresence();
            p.State<Note>("phone", "order", durable: false).EndsWithPresence();
        });
        var viewers = Enumerable.Range(0, 100).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var key in new[] { "a", "b" })
        {
            engine.SetViewers("order", key, viewers);
            foreach (var id in viewers)
                engine.SetState("phone", key, id.ToString("N"), new Note("here"), new Originator(OriginatorKind.Contact, id));
        }

        engine.SetViewers("order", "a", viewers[50..]);
        engine.SetViewers("order", "a", viewers);
        Assert.Equal(viewers[50..].Select(id => id.ToString("N")).Order(StringComparer.Ordinal), engine.State<Note>("phone", "a").Keys.Order(StringComparer.Ordinal));
        Assert.Equal(100, engine.State<Note>("phone", "b").Count);
    }

    [Fact]
    public async Task Updates_in_the_double_need_and_keep_each_writers_visit()
    {
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        var author = new CallDouble { Originator = new Originator(OriginatorKind.Contact, ada) };
        var editor = new CallDouble { Originator = new Originator(OriginatorKind.Contact, ben) };
        await using var engine = new EngineDouble(p =>
        {
            p.Scope("order").WithoutRecord("test").Allow(Rule.SignedIn()).TrackPresence();
            p.State<Note>("phone", "order", durable: false).EndsWithPresence();
            p.Operation<Note, None>("update").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
            {
                await context.State.UpdateAsync<Note>("phone", "a", "one", _ => input, cancel);
                return None.Value;
            });
        });
        engine.SetViewers("order", "a", ada);
        await engine.CallAsync<None>("update", new Note("first"), author, Cancel);
        var absent = await Assert.ThrowsAsync<PortaqorException>(() => engine.CallAsync<None>("update", new Note("absent"), editor, Cancel));
        Assert.Equal(ErrorCode.Conflict, absent.Code);
        engine.SetViewers("order", "a", ada, ben);
        await engine.CallAsync<None>("update", new Note("second"), editor, Cancel);
        await engine.CallAsync<None>("update", new Note("third"), author, Cancel);
        Assert.Single(engine.State<Note>("phone", "a"));
        engine.SetViewers("order", "a", ada);
        Assert.Empty(engine.State<Note>("phone", "a"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_missing_viewer_aborts_every_staged_change(bool append)
    {
        await using var engine = new EngineDouble(p =>
        {
            p.Scope("order").WithoutRecord("test").Allow(Rule.SignedIn()).TrackPresence();
            p.State<Note>("phone", "order", durable: false).EndsWithPresence();
            p.State<Note>("saved", "order");
            p.Operation<None, None>("write").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, _, cancel) =>
            {
                await context.State.SetAsync("saved", "a", "one", new Note("first"), cancel);
                if (append) await context.State.AppendAsync("phone", "a", new Note("second"), 2, cancel);
                else await context.State.SetAsync("phone", "a", "one", new Note("second"), cancel);
                return None.Value;
            });
        });
        var error = await Assert.ThrowsAsync<PortaqorException>(() => engine.CallAsync<None>("write", cancellationToken: Cancel));
        Assert.Equal(ErrorCode.Conflict, error.Code);
        Assert.Empty(engine.State<Note>("saved", "a"));
    }

    [Fact]
    public async Task Private_registration_lifetime_and_details_limits_apply_in_the_double()
    {
        var receiver = Guid.NewGuid();
        var caller = new CallDouble { Originator = new Originator(OriginatorKind.Contact, Guid.NewGuid()) };
        await using var engine = new EngineDouble(p =>
        {
            p.Scope("order").WithoutRecord("test").Allow(Rule.SignedIn()).TrackPresence(includeContactIds: true).Details<Note>(false, 32);
            p.State<Note>("phone", "order", new StateOptions { RequireAudience = true, IncludeAuthor = true, MaxValueBytes = 32 });
            p.Operation<None, None>("unaddressed").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, _, cancel) =>
            {
                await context.State.SetAsync("phone", "a", "one", new Note("here"), cancel);
                return None.Value;
            });
            p.Operation<None, None>("write").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, _, cancel) =>
            {
                var policy = new StateWriteOptions(TimeSpan.FromSeconds(2), new LiveAudience(contacts: [receiver]));
                await context.State.SetAsync("phone", "a", "one", new Note("here"), policy, cancel);
                return None.Value;
            });
            p.Operation<None, Copied>("read").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle(async (context, _, cancel) =>
                new Copied((await context.State.GetAsync<Note>("phone", "a", cancel)).Values.SingleOrDefault()?.Text ?? "none"));
        });
        Assert.Throws<PortaqorException>(() => engine.SetViewers("order", "a", new PresentContact<Note>(receiver, engine.Now, new Note(new string('x', 32)))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.CallAsync<None>("unaddressed", null, caller, Cancel));
        await engine.CallAsync<None>("write", null, caller, Cancel);
        Assert.Equal("here", (await engine.CallAsync<Copied>("read", null, caller, Cancel))!.Name);
        engine.Advance(TimeSpan.FromSeconds(2));
        Assert.Empty(engine.State<Note>("phone", "a"));
    }

    private sealed class Circle
    {
        public Circle Self => this;
    }

    private sealed class Lossy
    {
        public string? Kept { get; init; }

        [JsonIgnore]
        public string? Lost { get; init; }
    }

    private sealed class Answers(Queue<Func<HttpResponseMessage>> answers) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answers.Dequeue()());
    }
}

public sealed record Note(string Text);

public sealed record Notice(string Text);

public sealed record Counter(int Value);

public sealed record Seen(string Text, Guid Contact);

public sealed record OrderName(string Smp_Name);

public sealed record Greeting(string Text);

public sealed class OrderReader(Greeting greeting) : IHandler<RecordContext, CopyOrder, Copied>
{
    public async Task<Copied> HandleAsync(RecordContext context, CopyOrder input, CancellationToken cancellationToken)
    {
        var name = (await context.Record.ReadAsync<OrderName>(cancellationToken)).Smp_Name;
        await context.Record.UpdateAsync(new { smp_name = "O-2" }, cancellationToken);
        using var reader = new StreamReader(await context.File.OpenReadAsync(cancellationToken));
        var viewers = await context.Live.Presence.CountAsync("order", input.OrderId, cancellationToken);
        return new Copied($"{name} {await reader.ReadToEndAsync(cancellationToken)} {context.Authorization.Roles[0]} {viewers} {greeting.Text}");
    }
}
