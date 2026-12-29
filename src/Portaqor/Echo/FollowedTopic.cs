using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Threshold;

namespace Portaqor.Echo;

/// <summary>
/// What is asked about one topic. It is equal for the same topic on every tab of a contact, so it is asked once for all of them.
/// The default value stands for the contact itself.
/// </summary>
internal readonly record struct Question(Guid Job, ScopeDefinition? Scope, ScopeKey Key)
{
    public static Question AboutContact => default;

    public static Question AboutJob(Guid id) => new(id, null, default);

    public static Question AboutScope(ScopeDefinition scope, ScopeKey key) => new(Guid.Empty, scope, key);

    /// <summary>What a page follows, and the jobs that it sees with it.</summary>
    public IEnumerable<Question> WithShownJobs()
    {
        yield return this;
        foreach (var shown in Scope?.ShownJobs ?? []) yield return AboutScope(shown, Key);
    }
}

/// <summary>One topic of one stream.</summary>
internal sealed class FollowedTopic(Question question)
{
    public Question Question { get; } = question;

    /// <summary>For a scope with its own interval. Zero while the rule has not allowed this subscription.</summary>
    public long RecheckAt { get; set; }

    /// <summary>The last invalidation observed before this scope grant was requested.</summary>
    public long Version { get; set; }

    /// <summary>Scoped audience messages require both the scope and the contact permission.</summary>
    public bool IsAudience { get; init; }

    /// <summary>Jobs that a followed scope shows, whose list the page has not got yet. Their events alone say nothing about a job that runs already.</summary>
    public bool NeedsList { get; set; } = question.Scope?.Shown is not null;

    /// <summary>Addresses from the grant, including site broadcasts where applicable. Empty until the first permission.</summary>
    public string[] Addresses { get; set; } = [];

    /// <summary>
    /// The events after this position wait, because nobody knows whether they are allowed. Null while they are delivered.
    /// </summary>
    public EventPosition? HeldFrom { get; set; }

    /// <summary>The last answer was no, which has ended the stream. The other topics of the stream are still allowed.</summary>
    public bool IsRefused { get; set; }

    public TopicAnswer Grant(SiteRuntime site, TopicAnswer answer, TopicAnswer contact)
    {
        if (!IsAudience || answer.Answer != ScopeAnswer.Allowed) return answer;
        if (contact.Answer != ScopeAnswer.Allowed) return new TopicAnswer(contact.Answer, null, Reason: contact.Reason);
        var address = Addresses.Length > 0 ? Addresses[0] : Topics.Audience(site, Question.Scope!.Name, Question.Key);
        return answer with { Address = address, Broadcast = null, Audience = null };
    }
}
