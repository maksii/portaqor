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
}

/// <summary>One topic of one stream.</summary>
internal sealed class FollowedTopic(Question question)
{
    public Question Question { get; } = question;

    /// <summary>Scoped audience messages require both the scope and the contact permission.</summary>
    public bool IsAudience { get; init; }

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
        return contact.Answer == ScopeAnswer.Allowed
            ? new TopicAnswer(ScopeAnswer.Allowed, Topics.Audience(site, Question.Scope!.Name, Question.Key))
            : new TopicAnswer(contact.Answer, null, Reason: contact.Reason);
    }
}
