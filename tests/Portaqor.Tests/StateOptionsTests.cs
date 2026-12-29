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
