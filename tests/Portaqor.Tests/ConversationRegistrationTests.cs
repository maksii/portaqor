using Portaqor.Definitions;
using Portaqor.TestKit;

namespace Portaqor.Tests;

public sealed class ConversationRegistrationTests
{
    internal sealed record Approval(bool Ok);

    [Fact]
    public void A_conversation_tracks_viewers_without_publishing_them_and_validates_its_bounds()
    {
        var idle = TimeSpan.FromHours(1);
        var scope = TestModel.Valid(p => Scope(p).Conversations<Approval>(50, idle)).Scopes["order"];
        Assert.Equal(PresenceMode.Counts, scope.Presence);
        Assert.False(scope.AnnouncesPresence);
        Assert.Equal(TimeSpan.FromSeconds(5), scope.LeaveAfter);
        Assert.Equal((50, idle, typeof(Approval)), (scope.Conversation!.Keep, scope.Conversation.Idle, scope.Conversation.Message.Type));
        Assert.Contains("1 to 100", Problem(0, idle), StringComparison.Ordinal);
        Assert.Contains("1 to 100", Problem(101, idle), StringComparison.Ordinal);
        Assert.Contains("idle time", Problem(2, TimeSpan.Zero), StringComparison.Ordinal);
        Assert.Contains("idle time", Problem(2, TimeSpan.FromHours(25)), StringComparison.Ordinal);
        Assert.Contains("Conversations is called twice", TestModel.OneProblem(p => Scope(p).Conversations<Approval>(2, idle).Conversations<Approval>(2, idle)), StringComparison.Ordinal);

        static ScopeBuilder Scope(PortaqorBuilder p) => p.Scope("order").OnRecord("smp_order").Allow(Rule.Baseline());
        static string Problem(int keep, TimeSpan idle) => TestModel.OneProblem(p => Scope(p).Conversations<Approval>(keep, idle));
    }
}
