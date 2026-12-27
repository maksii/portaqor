namespace Portaqor.Tests.Rift;

/// <summary>A named job is a fixed, authorized destination, checked before a caller can send anything.</summary>
public sealed class EventStartTests
{
    private static readonly (string, string?) Key = ("Portaqor:Callers:plugin:KeyHashes", "sha256:" + new string('a', 64));

    public sealed record Submission(Guid OrganizationId, Guid InitiatingUserId, Guid RequestId) : IDataversePluginEvent;

    [Fact]
    public void The_plugin_contract_supplies_its_own_id_and_does_not_accept_a_second_source()
    {
        TestModel.Valid(p => p.Caller("plugin", CallerSignIn.ApiKey("x-key"))
            .DataversePlugin<Submission>("direct").Handle((_, _, _) => Task.CompletedTask), changes: Key);
        Assert.Contains("Remove EventId", TestModel.OneProblem(p => p.Caller("plugin", CallerSignIn.ApiKey("x-key"))
            .DataversePlugin<Submission>("direct").EventIdHeader("x-id").Handle((_, _, _) => Task.CompletedTask), changes: Key), StringComparison.Ordinal);
    }

    [Fact]
    public void The_destination_can_be_registered_later_and_mapping_waits_for_a_delivery()
    {
        TestModel.Valid(p =>
        {
            var caller = p.Caller("plugin", CallerSignIn.ApiKey("x-key"));
            caller.Event<Request>("direct").EventIdHeader("x-id").Starts("review");
            caller.DataverseTableEvent("changed", "smp_order").Starts<Request>("review", _ => throw new InvalidOperationException());
            p.Job<Request, None>("review").WithoutRecord("test").Allow(Rule.Any(Rule.SignedIn(), Rule.Callers("plugin"))).Handle(Done);
        }, changes: Key);
    }

    [Fact]
    public void An_event_must_have_exactly_one_destination()
    {
        Assert.Contains("not registered", Problem(_ => { }), StringComparison.Ordinal);
        Assert.Contains("Handle or Starts", Problem(p => Job(p), entry => entry.Handle((_, _, _) => Task.CompletedTask)), StringComparison.Ordinal);
        Assert.Contains("Starts is called twice", Problem(p => Job(p), entry => entry.Starts("review")), StringComparison.Ordinal);
    }

    [Fact]
    public void The_named_job_must_accept_the_caller_on_every_site_and_the_mapped_input_without_a_file()
    {
        Assert.Contains("cannot start", Problem(p => Job(p, Rule.SignedIn())), StringComparison.Ordinal);
        Assert.Contains("cannot start", Problem(p => Job(p, Rule.All(Rule.Systems(), Rule.Callers("other")))), StringComparison.Ordinal);
        Assert.Contains("needs a file", Problem(p => Job(p, file: true)), StringComparison.Ordinal);
        Assert.Contains("input", Problem(p => p.Job<None, None>("review").WithoutRecord("test").Allow(Rule.Systems()).Handle((_, _, _) => Task.FromResult(None.Value))), StringComparison.Ordinal);
        Assert.Contains("'partners'", TestModel.OneProblem(p =>
        {
            p.Caller("plugin", CallerSignIn.ApiKey("x-key")).OnSites("customers", "partners").Event<Request>("direct").EventIdHeader("x-id").Starts("review");
            p.Job<Request, None>("review").WithoutRecord("test").OnSites("customers").Allow(Rule.Systems()).Handle(Done);
        }, TestModel.Named(), Key), StringComparison.Ordinal);
    }

    [Fact]
    public void A_caller_rule_matches_exact_names_and_never_grants_a_schedule_with_the_same_name()
    {
        string[] names = ["plugin", "reviews"];
        var rule = Assert.IsType<CallersRule>(Rule.Callers(names));
        names[0] = "other";
        Assert.True(rule.Allows(new Originator(OriginatorKind.System, Name: "plugin")));
        Assert.True(rule.Allows(new Originator(OriginatorKind.System, Name: "reviews")));
        Assert.False(rule.Allows(new Originator(OriginatorKind.System, Name: "other")));
        Assert.False(rule.Allows(new Originator(OriginatorKind.System, Name: "Plugin")));
        Assert.False(rule.Allows(new Originator(OriginatorKind.Schedule, Name: "plugin")));
        Assert.False(rule.Allows(new Originator(OriginatorKind.Contact, Guid.NewGuid(), Name: "plugin")));
        Assert.Throws<ArgumentException>(() => Rule.Callers());
        Assert.Throws<ArgumentException>(() => Rule.Callers("plugin", " "));
        Assert.Throws<ArgumentException>(() => Rule.Callers("webhook"));
    }

    [Fact]
    public void A_schedule_cannot_start_a_job_that_requires_a_named_caller_even_when_the_name_matches()
    {
        Assert.Contains("Rule.Systems()", TestModel.OneProblem(p =>
        {
            Job(p, Rule.All(Rule.Systems(), Rule.Callers("plugin")));
            p.Schedule("plugin", "0 0 * * *", "UTC").Starts("review", new Request(Guid.NewGuid()));
        }), StringComparison.Ordinal);
    }

    public sealed record Request(Guid Id);

    private static string Problem(Action<PortaqorBuilder> register, Action<EventBuilder<Request>>? extra = null) =>
        TestModel.OneProblem(p =>
        {
            var entry = p.Caller("plugin", CallerSignIn.ApiKey("x-key")).Event<Request>("direct").EventIdHeader("x-id");
            entry.Starts("review");
            extra?.Invoke(entry);
            register(p);
        }, changes: Key);

    private static void Job(PortaqorBuilder p, Rule? rule = null, bool file = false)
    {
        var job = p.Job<Request, None>("review").WithoutRecord("test").Allow(rule ?? Rule.Systems());
        if (file) job.AcceptsFile(1, ".txt");
        job.Handle(Done);
    }

    private static Task<None> Done(JobContext context, Request request, CancellationToken cancellationToken) => Task.FromResult(None.Value);
}
