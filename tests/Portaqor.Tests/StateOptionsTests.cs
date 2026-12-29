namespace Portaqor.Tests;

public sealed class StateOptionsTests
{
    internal sealed record Note(string Text);

    [Fact]
    public void A_registration_can_tighten_but_cannot_lift_the_limits()
    {
        Assert.Contains("MaxKept", State(new StateOptions { MaxKept = 0 }), StringComparison.Ordinal);
        Assert.Contains("MaxKept", State(new StateOptions { MaxKept = 101 }), StringComparison.Ordinal);
        Assert.Contains("MaxValueBytes", State(new StateOptions { MaxValueBytes = 65_537 }), StringComparison.Ordinal);
        Assert.Contains("EndsWithPresence", State(new StateOptions { EndsWithPresence = true }), StringComparison.Ordinal);
        Assert.Contains("expire", State(new StateOptions { ExpiresAfter = TimeSpan.Zero }), StringComparison.Ordinal);
        Assert.Contains("Capacity", Cards(new ContactCardOptions { Capacity = 0 }), StringComparison.Ordinal);
        Assert.Contains("BatchSize", Cards(new ContactCardOptions { BatchSize = 401 }), StringComparison.Ordinal);
        Assert.Contains("MaxContacts", Cards(new ContactCardOptions { MaxContacts = 5001 }), StringComparison.Ordinal);
        Assert.Contains("Details", Scope(scope => scope.Details<Note>(true, 1025)), StringComparison.Ordinal);
        Assert.Contains("PollPresenceFor", Scope(scope => scope.PollPresenceFor(TimeSpan.FromSeconds(16), TimeSpan.Zero)), StringComparison.Ordinal);
        Assert.Contains("PollPresenceFor", Scope(scope => scope.PollPresenceFor(TimeSpan.Zero, TimeSpan.FromSeconds(91))), StringComparison.Ordinal);

        static string State(StateOptions options) => TestModel.OneProblem(p => p.ServerState<Note>("note", options));
        static string Cards(ContactCardOptions options) => TestModel.OneProblem(p => p.ContactCards(options, "fullname"));
        static string Scope(Action<ScopeBuilder> configure) => TestModel.OneProblem(p =>
            configure(p.Scope("order").WithoutRecord("test").Allow(Rule.SignedIn()).TrackPresence(includeContactIds: true)));
    }

    [Fact]
    public void The_same_state_options_take_defaults_from_each_registration()
    {
        var defaults = new StateOptions();
        var tied = defaults with { EndsWithPresence = true };
        Assert.False(tied.AllowRoleAudience);
        var states = TestModel.Valid(p =>
        {
            p.Scope("form").WithoutRecord("test").Allow(Rule.SignedIn()).TrackPresence();
            p.Scope("shared").WithoutRecord("test").OnSites("customers").SharedWith("partners").Allow(Rule.SignedIn());
            p.State<Note>("open", "form", defaults);
            p.State<Note>("bound", "form", tied);
            p.State<Note>("fluent", "form", defaults).EndsWithPresence();
            p.State<Note>("all", "shared", defaults);
            p.ServerState<Note>("secret", defaults);
        }, TestModel.Named()).States;

        Assert.True(states["open"].Options.AnnounceChanges);
        Assert.True(states["open"].Options.AllowRoleAudience);
        Assert.False(states["bound"].Options.AllowRoleAudience);
        Assert.False(states["fluent"].Options.AllowRoleAudience);
        Assert.False(states["all"].Options.AllowRoleAudience);
        Assert.False(states["secret"].Options.AnnounceChanges);
        Assert.True(states["secret"].Options.AllowRoleAudience);
        Assert.True(defaults.AnnounceChanges);
        Assert.True(defaults.AllowRoleAudience);
    }

    [Fact]
    public void Contradictory_scope_and_audience_options_fail_registration()
    {
        Assert.Contains("AllowRoleAudience", Scoped(new StateOptions { EndsWithPresence = true, AllowRoleAudience = true }), StringComparison.Ordinal);
        Assert.Contains("AllowRoleAudience", Scoped(new StateOptions { AllowRoleAudience = true, EndsWithPresence = true }), StringComparison.Ordinal);
        Assert.Contains("AllowRoleAudience", Scoped(new StateOptions { AllowRoleAudience = true }, fluent: true), StringComparison.Ordinal);
        Assert.Contains("AllowRoleAudience", TestModel.OneProblem(p =>
        {
            p.Scope("form").WithoutRecord("test").OnSites("customers").SharedWith("partners").Allow(Rule.SignedIn());
            p.State<Note>("note", "form", new StateOptions { AllowRoleAudience = true });
        }, TestModel.Named()), StringComparison.Ordinal);
        Assert.Contains("MaxKept", Scoped(new StateOptions { RequireAudience = true, MaxKept = 2 }), StringComparison.Ordinal);

        static string Scoped(StateOptions options, bool fluent = false) => TestModel.OneProblem(p =>
        {
            p.Scope("form").WithoutRecord("test").Allow(Rule.SignedIn()).TrackPresence();
            var state = p.State<Note>("note", "form", options);
            if (fluent) state.EndsWithPresence();
        });
    }

    [Fact]
    public void Unannounced_state_cannot_publish_its_schema_and_server_state_cannot_announce()
    {
        Assert.Contains("AnnounceChanges", TestModel.OneProblem(p =>
            p.ServerState<Note>("note", new StateOptions { AnnounceChanges = true })), StringComparison.Ordinal);
        Assert.Contains("ExportValueType", TestModel.OneProblem(p =>
            p.ServerState<Note>("note", new StateOptions { ExportValueType = true })), StringComparison.Ordinal);
        Assert.Contains("ExportValueType", TestModel.OneProblem(p =>
        {
            p.Scope("form").WithoutRecord("test").Allow(Rule.SignedIn());
            p.State<Note>("note", "form", new StateOptions { AnnounceChanges = false, ExportValueType = true });
        }), StringComparison.Ordinal);
    }

    [Fact]
    public void Only_conversation_scopes_can_choose_an_extended_return_window()
    {
        static void Register(PortaqorBuilder p, int seconds) =>
            p.Scope("form").WithoutRecord("test").Allow(Rule.SignedIn())
                .Conversations<Note>(1, TimeSpan.FromMinutes(10)).LeaveAfter(TimeSpan.FromSeconds(seconds));

        Assert.Equal(TimeSpan.FromMinutes(5), TestModel.Valid(p => Register(p, 300)).Scopes["form"].LeaveAfter);
        Assert.Contains("LeaveAfter", TestModel.OneProblem(p => Register(p, 301)), StringComparison.Ordinal);
        Assert.Contains("LeaveAfter", TestModel.OneProblem(p => p.Scope("form").WithoutRecord("test").Allow(Rule.SignedIn())
            .TrackPresence(includeContactIds: true).Details<Note>().LeaveAfter(TimeSpan.FromMinutes(5))), StringComparison.Ordinal);
    }

    [Fact]
    public void Join_hints_can_stay_enabled_while_detail_changes_are_private()
    {
        var scope = TestModel.Valid(p => p.Scope("order").WithoutRecord("test").Allow(Rule.SignedIn())
            .TrackPresence(includeContactIds: true, announceChanges: true).Details<Note>(announceChanges: false)).Scopes["order"];
        Assert.True(scope.AnnouncesPresence);
        Assert.False(scope.AnnouncesDetails);
        Assert.Equal(1024, scope.MaxDetailBytes);
        Assert.Equal((TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(90)), (scope.PollLifetime, scope.HiddenPollLifetime));
    }
}
