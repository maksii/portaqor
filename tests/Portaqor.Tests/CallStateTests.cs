using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.Pipeline;
using Portaqor.Storage;
using Portaqor.TestKit;
using Reference = Portaqor.Calls.Reference;
using Portaqor.Threshold;
using Portaqor.Traverse;
using Portaqor.Vestige;

namespace Portaqor.Tests;

public sealed class CallStateTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly CallFactory _factory;

    // No test here reaches a module.
    public CallStateTests() => _factory = new CallFactory(
        null!, null!, null!, null!, null!, null!, new WorkUnits(new LostDatabase(), new NoSignal(), NullLogger<UnitOfWork>.Instance),
        _time,
        NullLoggerFactory.Instance);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task What_a_handler_saves_goes_into_the_unit_of_work_around_it()
    {
        var call = Create();
        var outer = _factory.Units.Begin();
        var inner = _factory.Units.Begin();
        var seen = new List<UnitOfWork>();

        await call.InUnitOfWorkAsync(outer, async () =>
        {
            await call.SaveAsync("event", seen.Add, Token);
            await call.InUnitOfWorkAsync(inner, async () =>
            {
                await Task.Yield();
                await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => call.SaveAsync("event", work => { lock (seen) seen.Add(work); }, Token), Token)));
                return 0;
            });
            await call.SaveAsync("event", seen.Add, Token);
            return 0;
        });

        Assert.Equal([outer, inner, inner, outer], seen);
        // Outside there is none, so a new one is committed at once. It is empty, so no database is asked.
        await call.SaveAsync("event", work => Assert.DoesNotContain(work, seen), Token);
    }

    [Fact]
    public async Task A_read_only_operation_cannot_save_or_write()
    {
        var call = Create(readOnly: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => call.SaveAsync("event", _ => { }, Token));
        Assert.Throws<InvalidOperationException>(() => call.Effects.Begin("update"));
        Assert.False(call.Effects.Possible);
    }

    [Fact]
    public void Only_a_refusal_of_the_only_write_makes_a_retry_safe()
    {
        var effects = new CallEffects(readOnly: false);
        Assert.False(effects.Possible);

        effects.Begin("update");
        Assert.True(effects.Possible);
        effects.Refused();
        Assert.False(effects.Possible);

        effects.Begin("second update");
        effects.Refused();
        Assert.True(effects.Possible);
    }

    [Fact]
    public async Task A_held_gate_waits_and_a_closed_one_throws_everywhere()
    {
        var call = Create();
        var context = ContextFactory.Create(call);
        call.Gate.Hold();
        var waiting = call.Gate.PassAsync(Token).AsTask();
        Assert.False(waiting.IsCompleted);
        Assert.Equal("customers", context.Site.Name);

        call.Gate.Open();
        await waiting;

        call.Gate.Hold();
        var refused = call.Gate.PassAsync(Token).AsTask();
        var reason = new PortaqorException(ErrorCode.Denied, "Access ended.");
        call.Gate.Close(reason);
        call.Gate.Close(new InvalidOperationException("later"));
        Assert.Same(reason, await Assert.ThrowsAsync<PortaqorException>(() => refused));
        await Assert.ThrowsAsync<PortaqorException>(() => call.SaveAsync("event", _ => { }, Token));
    }

    [Fact]
    public async Task A_confirmed_wait_does_not_replace_an_access_refusal_or_let_a_held_request_through()
    {
        var gate = new CallGate();
        gate.Hold();
        var request = gate.PassAsync(Token).AsTask();
        var refusal = new PortaqorException(ErrorCode.Denied, "Access ended.");
        gate.Close(refusal);
        gate.Suspend();
        Assert.Same(refusal, await Assert.ThrowsAsync<PortaqorException>(() => request));
        Assert.Same(refusal, Assert.Throws<PortaqorException>(gate.ThrowIfClosed));
    }

    [Fact]
    public async Task A_check_does_not_wait_at_the_gate_that_it_opens()
    {
        var call = Create();
        call.Input = None.Value;
        call.Gate.Hold();

        var check = call.ForCheck();

        await check.Gate.PassAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.True(check.IsCheck);
        Assert.False(call.IsCheck);
        Assert.Same(call.Input, check.Input);
        Assert.Same(call.Timings, check.Timings);
        Assert.Same(check, check.ForCheck());
    }

    [Fact]
    public async Task Repeated_checks_create_only_the_services_they_use_and_publish_each_once()
    {
        var call = Create();
        var checks = new CallState[1000];
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < checks.Length; i++) checks[i] = call.ForCheck();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        TestContext.Current.TestOutputHelper?.WriteLine($"1,000 check contexts took {bytes} bytes");

        var check = checks[0];
        var all = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => (check.SiteInfos, check.LogScope), Token)));
        Assert.All(all, values =>
        {
            Assert.Same(check.SiteInfos, values.SiteInfos);
            Assert.Same(check.LogScope, values.LogScope);
        });
        Assert.NotSame(call.SiteInfos, check.SiteInfos);
        Assert.NotSame(checks[1].LogScope, check.LogScope);
        var missing = Assert.Throws<InvalidOperationException>(() => check.Record);
        Assert.Same(missing, Assert.Throws<InvalidOperationException>(() => check.Record));
        await Task.WhenAll(Enumerable.Range(0, 32).Select(i => Task.Run(() => check.Answers.Enqueue(i), Token)));
        Assert.Equal(Enumerable.Range(0, 32), check.Entered.Cast<int>().Order());
        Assert.Empty(call.Entered);
        Assert.InRange(bytes, 0, 1_200_000);
    }

    [Fact]
    public void A_write_inside_a_check_counts_for_the_call()
    {
        var call = Create();
        call.ForCheck().Effects.Begin("update as application");

        Assert.True(call.Effects.Possible);
        Assert.Throws<InvalidOperationException>(() => Create(readOnly: true).ForCheck().Effects.Begin("update as application"));
    }

    [Fact]
    public async Task A_lost_job_closes_the_gate()
    {
        var call = Create();

        await Assert.ThrowsAsync<JobLostException>(() => call.SaveAsync("event", work => work.Add(WorkPhase.Write, "SELECT 1", []), Token));

        Assert.True(call.Gate.IsClosed);
        await Assert.ThrowsAsync<JobLostException>(() => call.Gate.PassAsync(Token).AsTask());
    }

    [Theory]
    [InlineData(typeof(RecordContext))]
    [InlineData(typeof(ListContext))]
    [InlineData(typeof(CreateContext))]
    [InlineData(typeof(RecordJobContext))]
    [InlineData(typeof(EventContext))]
    public void Every_member_of_a_context_stops_when_the_job_waits(Type type)
    {
        var call = Create();
        var context = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null, [call], null)!;
        call.Gate.Close(new JobSuspendedException());

        foreach (var property in type.GetProperties())
        {
            // The one answer that a handler needs after the stop: why.
            if (property.Name == nameof(WorkContext.StopReason)) continue;
            var exception = Assert.Throws<TargetInvocationException>(() => property.GetValue(context));
            Assert.IsType<JobSuspendedException>(exception.InnerException);
        }
    }

    [Fact]
    public void A_context_made_by_a_test_can_replace_members_and_says_so()
    {
        var context = new FakeContext();

        Assert.Equal("fake", context.Reference);
        Assert.Throws<NotSupportedException>(() => context.Site);
    }

    [Fact]
    public async Task Parallel_work_counts_once_and_work_for_a_decision_counts_as_authorization()
    {
        var timings = new CallTimings(_time);
        await DecideAsync();
        using (timings.Measure(CallPart.Dataverse))
        using (timings.Measure(CallPart.Dataverse))
        {
            _time.Advance(TimeSpan.FromSeconds(2));
        }

        _time.Advance(TimeSpan.FromSeconds(4));

        Assert.Equal(TimeSpan.FromSeconds(1), timings[CallPart.Authorization]);
        Assert.Equal(TimeSpan.FromSeconds(2), timings[CallPart.Dataverse]);
        Assert.Equal(TimeSpan.FromSeconds(7), timings.Elapsed);

        async Task DecideAsync()
        {
            using var measurement = timings.Measure(CallPart.Authorization);
            await Task.Yield();
            using (timings.Measure(CallPart.Dataverse)) _time.Advance(TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public void A_refused_decision_throws_and_an_allowed_one_brings_the_row()
    {
        var call = Create();
        var authorization = new AuthorizationInfo("baseline", ["Customers"]);
        Assert.Equal(ErrorCode.Denied, Assert.Throws<PortaqorException>(() => call.Allow(Decision.Denied(authorization, "no permission"))).Code);

        var access = new RowAccess.Application(RowPredicate.Everything);
        var row = new CheckedRow("t", Guid.CreateVersion7(), "W/\"1\"", new Row("t", Guid.CreateVersion7(), new Dictionary<string, object?>()), 0, access);
        call.Allow(Decision.Allowed(authorization, access, row));

        Assert.Same(row, call.Row);
        Assert.Equal(["Customers"], call.Authorization.Roles);
    }

    [Fact]
    public void A_later_decision_changes_the_access_and_not_the_row()
    {
        var call = Create();
        var authorization = new AuthorizationInfo("baseline", []);
        call.Allow(Decision.Allowed(authorization, new RowAccess.Application(RowPredicate.Everything), Row("W/\"1\"")));
        var written = Row("W/\"2\"");
        call.Row = written;
        var refused = new RowAccess.Refused("The role was removed.");

        call.Renew(Decision.Allowed(authorization, refused, Row("W/\"1\"")));
        Assert.Same(refused, call.Decision!.Access);
        Assert.Same(written, call.Row);

        Assert.Throws<PortaqorException>(() => call.Renew(Decision.Denied(authorization, "gone")));
        Assert.Same(refused, call.Decision.Access);
    }

    [Fact]
    public void Only_a_deletion_of_the_own_row_is_remembered()
    {
        var call = Create();
        var row = Row("W/\"1\"");
        call.MarkDeleted(row.Table, row.Id);
        call.Allow(Decision.Allowed(new AuthorizationInfo("baseline", []), row.Access, row));
        call.MarkDeleted("other", row.Id);
        call.MarkDeleted(row.Table, Guid.CreateVersion7());
        Assert.False(call.RecordDeleted);

        call.MarkDeleted(row.Table, row.Id);
        Assert.True(call.RecordDeleted);
        Assert.Same(row, call.Row);
    }

    [Fact]
    public void A_refused_call_still_says_which_row_it_was_about()
    {
        var operation = TestModel.Valid(p => p.Operation<OneRow, None>("test").OnRecord("smp_case", input => input.Id, Privilege.Read).Allow(Rule.Baseline())
            .Handle((_, _, _) => Task.FromResult(None.Value))).Operations["test"];
        var call = _factory.Create(Start(TestModel.Create().Require().Sites.Sites[0]) with { Definition = operation });
        Assert.Null(call.About);
        var input = new OneRow(Guid.CreateVersion7());
        call.Input = input;

        Assert.Throws<PortaqorException>(() => call.Allow(Decision.Denied(new AuthorizationInfo("baseline", []), "no permission")));

        Assert.Equal(new RowReference("smp_case", input.Id), call.About);
        Assert.Equal(call.About, AuditEntry.For(call).Record);
    }

    [Fact]
    public void An_evaluator_does_not_see_the_input_of_a_file_action()
    {
        var operations = TestModel.Valid(p =>
        {
            p.Files("files", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.List);
            p.Operation<None, None>("test").WithoutRecord("r").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(None.Value));
        }).Operations;
        var id = Guid.CreateVersion7();

        var file = AccessRequest.For(Create(), operations["files.list"], new Portaqor.Files.FileListInput(id));

        Assert.Equal((id, null), (file.RecordId, file.Input));
        Assert.Same(None.Value, AccessRequest.For(Create(), operations["test"], None.Value).Input);
    }

    [Fact]
    public void Different_originators_and_parts_never_look_the_same()
    {
        var contact = Guid.CreateVersion7();
        Originator[] originators = [new(OriginatorKind.Contact, contact), new(OriginatorKind.Visitor), new(OriginatorKind.System, null, "nightly"), new(OriginatorKind.Schedule, null, "nightly")];

        Assert.Equal(4, originators.Select(originator => OriginatorText.Of(originator)).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(["contact", "visitor", "system:nightly", "schedule:nightly"], originators.Select(OriginatorText.WithoutPerson));
        Assert.NotEqual(KeyHash.Of("ab", "c"), KeyHash.Of("a", "bc"));
        Assert.Equal(KeyHash.Of("ab", "c"), KeyHash.Of("ab", "c"));
    }

    [Fact]
    public void Another_site_has_no_decision_and_changes_nothing()
    {
        var sites = TestModel.Create(settings: TestModel.Named()).Require().Sites;
        var call = _factory.Create(Start(sites.Find("customers")!));

        var other = call.ForSite(sites.Find("partners")!);

        Assert.Equal(("partners", call.Reference, null), (other.Site.Name, other.Reference, other.Decision));
        Assert.Throws<InvalidOperationException>(() => other.Effects.Begin("update"));
        Assert.Same(call, call.ForSite(call.Site));
    }

    [Fact]
    public void A_reference_can_be_read_aloud()
    {
        var references = Enumerable.Range(0, 1000).Select(_ => Reference.New()).ToList();

        Assert.All(references, reference => Assert.Matches("^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$", reference));
        Assert.Equal(1000, references.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Topics_of_shared_scopes_are_the_same_on_every_site()
    {
        var sites = TestModel.Create(settings: TestModel.Named()).Require().Sites;
        var (customers, partners) = (sites.Find("customers")!, sites.Find("partners")!);

        Assert.Equal(Topics.Scope(customers, true, "case", "a"), Topics.Scope(partners, true, "case", "a"));
        Assert.NotEqual(Topics.Scope(customers, false, "case", "a"), Topics.Scope(partners, false, "case", "a"));
    }

    private static CheckedRow Row(string etag) =>
        new("t", new Guid("20000000-0000-0000-0000-000000000001"), etag, new Row("t", Guid.Empty, new Dictionary<string, object?>()), 0, new RowAccess.Application(RowPredicate.Everything));

    private CallState Create(bool readOnly = false) => _factory.Create(Start(TestModel.Create().Require().Sites.Sites[0]) with { ReadOnly = readOnly });

    private static CallStart Start(Configuration.SiteRuntime site) => new()
    {
        Kind = CallKind.Operation,
        Name = "operation test",
        Site = site,
        Originator = new Originator(OriginatorKind.Contact, Guid.CreateVersion7()),
        Reference = Reference.New(),
        Services = null!,
        Definition = TestModel.Valid(p => p.Operation<None, None>("test").WithoutRecord("r").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(None.Value))).Operations["test"],
    };

    private sealed record OneRow(Guid Id);

    private sealed class LostDatabase : IDatabase
    {
        public Npgsql.NpgsqlDataSource Source => throw new NotSupportedException();

        public Npgsql.NpgsqlDataSource Unprepared => throw new NotSupportedException();

        public bool IsAvailable => true;

        public ValueTask<Npgsql.NpgsqlConnection> OpenAsync(CancellationToken cancellationToken) => throw new JobLostException();
    }

    private sealed class FakeContext : OperationContext
    {
        public override string Reference => "fake";
    }

    private sealed class NoSignal : IChangeSignal
    {
        public void Ring(string hint) { }

        public IDisposable Subscribe(string prefix, Action<string> receive, Action? connected = null) => throw new NotSupportedException();
    }
}
