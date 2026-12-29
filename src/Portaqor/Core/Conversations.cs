namespace Portaqor;

/// <summary>One site and record or application key. A host chooses the same rules for all viewers here.</summary>
public sealed record ConversationAddress(string Environment, string Site, string Scope, string Key);

/// <summary>Which entries a new participant can see.</summary>
public enum ConversationHistory
{
    /// <summary>All retained entries.</summary>
    Retained,

    /// <summary>Only entries sent from the first conversation read, open or send of this visit. The invitation rule applies to private groups.</summary>
    SinceJoin,
}

/// <summary>When a private invitation starts a visit with <see cref="ConversationHistory.SinceJoin"/>.</summary>
public enum ConversationInvitation
{
    /// <summary>Join when the starter selects the viewer. The first message is visible.</summary>
    JoinWhenInvited,

    /// <summary>Join only on the first private read, open or send. Discovering the invitation leaves earlier entries hidden.</summary>
    JoinOnFirstUse,
}

/// <summary>Who may talk together on this key.</summary>
public enum ConversationAudience
{
    /// <summary>Allow both conversations for everybody and private groups.</summary>
    Both,

    /// <summary>Allow only the conversation for everybody.</summary>
    EveryoneOnly,

    /// <summary>Allow only chosen viewers. Needs room for the starter and another viewer. A read of the key still discovers viewers and invitations.</summary>
    PrivateOnly,
}

/// <summary>Who may delete a conversation before its idle time or last departure.</summary>
public enum ConversationEnd
{
    /// <summary>Any participant.</summary>
    Participant,

    /// <summary>Only the contact who started it.</summary>
    Starter,

    /// <summary>Nobody. The idle time, last departure and erasure still apply.</summary>
    Automatic,
}

/// <summary>Server rules for conversations. Defaults preserve the behavior of the two-argument registration.</summary>
public sealed record ConversationOptions
{
    /// <summary>What a new participant sees. Defaults to entries sent since joining.</summary>
    public ConversationHistory History { get; init; } = ConversationHistory.SinceJoin;

    /// <summary>Defaults to selection. JoinOnFirstUse needs SinceJoin and a policy that allows opening private groups.</summary>
    public ConversationInvitation Invitation { get; init; }

    /// <summary>Optional lower limit for this key, from one message to the registered maximum.</summary>
    public int? KeepAtMost { get; init; }

    /// <summary>Optional shorter idle time for this key, from one second to the registered maximum.</summary>
    public TimeSpan? IdleAtMost { get; init; }

    /// <summary>Allow everybody, chosen viewers or both. Defaults to both.</summary>
    public ConversationAudience Audience { get; init; }

    /// <summary>Who may end a conversation early. Defaults to any participant.</summary>
    public ConversationEnd End { get; init; }

    /// <summary>Keep per-visit read marks and return unread counts. When off, unread stays zero and marking is refused.</summary>
    public bool TrackUnread { get; init; } = true;

    /// <summary>End a conversation after the number of participants present falls below this value. Defaults to one.</summary>
    public int MinParticipants { get; init; } = 1;

    /// <summary>Require every private recipient for a send. Defaults to one other viewer. Enable only when private groups can open.</summary>
    public bool RequireAllRecipients { get; init; }

    /// <summary>Show the database time of each retained entry. Defaults to true.</summary>
    public bool ShowTime { get; init; } = true;

    /// <summary>Maximum UTF-8 bytes per validated message, 1 to 4096.</summary>
    public int MaxMessageBytes { get; init; } = 4096;

    /// <summary>Refuse conversation requests when more than this many viewers follow the key, 1 to 1000.</summary>
    public int MaxViewers { get; init; } = 1000;

    /// <summary>Maximum members of a private conversation including its starter, 2 to 20.</summary>
    public int MaxPrivateParticipants { get; init; } = 20;

    /// <summary>Maximum simultaneous private groups started by one contact on this key, 1 to 50.</summary>
    public int MaxPrivateConversations { get; init; } = 50;

    /// <summary>Called under the opening lock on every new room. Return false to refuse the open. Keep this check short.</summary>
    public Func<ConversationOpening, bool>? CanOpen { get; init; }

    /// <summary>How long CanOpen sees the last end for the same key and group. Defaults to the idle interval. Zero forgets immediately.</summary>
    public TimeSpan? RememberEndFor { get; init; }

    /// <summary>Receive committed lifecycle changes in a service scope. Delivery requires a valid policy with a handler. Use the event number to tolerate retries.</summary>
    public Func<IServiceProvider, ConversationChange, CancellationToken, Task>? OnChange { get; init; }

    /// <summary>How long to retry an undelivered lifecycle change, from one second to a day.</summary>
    public TimeSpan ChangeRetention { get; init; } = TimeSpan.FromDays(1);

    /// <summary>Allow handlers on this site to end rooms through ILive.Conversations.</summary>
    public bool AllowServerEnd { get; init; }

    /// <summary>Keep the author of each sending visit available to host handlers until the conversation ends.</summary>
    public bool ResolveAuthors { get; init; }

    /// <summary>Allow server handlers to resolve all participating visits, including readers, until the conversation ends.</summary>
    public bool ResolveParticipants { get; init; }

    internal static readonly ConversationOptions Default = new();

    internal string? Problem(int maxKeep, TimeSpan maxIdle) =>
        RetentionProblem(maxKeep, maxIdle) ?? LimitProblem() ?? ParticipationProblem() ?? PrivateProblem();

    private string? RetentionProblem(int maxKeep, TimeSpan maxIdle)
    {
        if (ChangeRetention < TimeSpan.FromSeconds(1) || ChangeRetention > TimeSpan.FromDays(1))
            return "ChangeRetention must be between one second and one day.";
        if (RememberEndFor is { } remember && (remember < TimeSpan.Zero || remember > TimeSpan.FromDays(1) || CanOpen is null))
            return "RememberEndFor needs CanOpen and a duration between zero and one day.";
        if (KeepAtMost is { } keep && (keep < 1 || keep > maxKeep)) return "KeepAtMost must be between one and the registered limit.";
        if (IdleAtMost is { } idle && (idle < TimeSpan.FromSeconds(1) || idle > maxIdle))
            return "IdleAtMost must be between one second and the registered idle time.";
        return null;
    }

    private string? ParticipationProblem()
    {
        if (!Enum.IsDefined(Invitation) || (Invitation == ConversationInvitation.JoinOnFirstUse && History != ConversationHistory.SinceJoin))
            return "Choose JoinWhenInvited or combine JoinOnFirstUse with SinceJoin.";
        if (!Enum.IsDefined(History) || !Enum.IsDefined(Audience) || !Enum.IsDefined(End))
            return "Choose a known history, audience and end policy.";
        if (MinParticipants < 1 || MinParticipants > MaxViewers)
            return "Choose MinParticipants between one and MaxViewers.";
        return null;
    }

    private string? PrivateProblem()
    {
        if (Audience != ConversationAudience.EveryoneOnly && MaxViewers >= 2 && MinParticipants <= MaxPrivateParticipants)
            return null;
        if (Audience == ConversationAudience.PrivateOnly)
            return "PrivateOnly requires MaxViewers of at least two and MinParticipants no greater than MaxPrivateParticipants.";
        // Both still allows public rooms. Hosts can reuse private size limits, but an explicit
        // invitation or recipient rule must apply to a group that can actually be opened.
        if (RequireAllRecipients) return "Enable RequireAllRecipients only when the audience and limits allow a private conversation.";
        if (Invitation == ConversationInvitation.JoinOnFirstUse) return "Choose JoinOnFirstUse only when the audience and limits allow a private conversation.";
        return null;
    }

    private string? LimitProblem()
    {
        if (MaxMessageBytes is < 1 or > 4096) return "MaxMessageBytes must be 1 to 4096.";
        if (MaxViewers is < 1 or > 1000) return "MaxViewers must be 1 to 1000.";
        if (MaxPrivateParticipants is < 2 or > 20) return "MaxPrivateParticipants must be 2 to 20.";
        if (MaxPrivateConversations is < 1 or > 50) return "MaxPrivateConversations must be 1 to 50.";
        return null;
    }
}
