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
        Assert.Equal(ConversationHistory.SinceJoin, scope.Conversation.Options.History);
        Assert.Equal(ConversationInvitation.JoinWhenInvited, scope.Conversation.Options.Invitation);
        foreach (var options in new ConversationOptions[]
        {
            new() { MinParticipants = 0 }, new() { MinParticipants = 3, MaxViewers = 2 },
            new() { MinParticipants = 3, Audience = ConversationAudience.PrivateOnly, MaxPrivateParticipants = 2 },
            new() { KeepAtMost = 3 }, new() { KeepAtMost = 0 }, new() { IdleAtMost = TimeSpan.Zero }, new() { IdleAtMost = TimeSpan.FromHours(2) },
            new() { History = ConversationHistory.Retained, Invitation = ConversationInvitation.JoinOnFirstUse }, new() { Invitation = (ConversationInvitation)99 },
            new() { History = (ConversationHistory)44 }, new() { End = (ConversationEnd)44 }, new() { Audience = (ConversationAudience)44 },
            new() { MaxMessageBytes = 4097 }, new() { MaxViewers = 1001 }, new() { MaxPrivateParticipants = 1 }, new() { MaxPrivateConversations = 51 },
        })
            Assert.Contains("Conversations", TestModel.OneProblem(p => Scope(p).Conversations<Approval>(2, idle, options)), StringComparison.Ordinal);

        Assert.Contains("1 to 100", Problem(0, idle), StringComparison.Ordinal);
        Assert.Contains("1 to 100", Problem(101, idle), StringComparison.Ordinal);
        Assert.Contains("idle time", Problem(2, TimeSpan.Zero), StringComparison.Ordinal);
        Assert.Contains("idle time", Problem(2, TimeSpan.FromHours(25)), StringComparison.Ordinal);
        Assert.Contains("Conversations is called twice", TestModel.OneProblem(p => Scope(p).Conversations<Approval>(2, idle).Conversations<Approval>(2, idle)), StringComparison.Ordinal);

        static ScopeBuilder Scope(PortaqorBuilder p) => p.Scope("order").OnRecord("smp_order").Allow(Rule.Baseline());
        static string Problem(int keep, TimeSpan idle) => TestModel.OneProblem(p => Scope(p).Conversations<Approval>(keep, idle));
    }
}
