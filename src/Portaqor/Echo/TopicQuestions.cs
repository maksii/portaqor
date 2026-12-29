using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Scry;
using Portaqor.Threshold;
using Portaqor.Traverse;

namespace Portaqor.Echo;

/// <summary>The answer about one topic, with its address when it is allowed. The reason of another answer is only for staff.</summary>
internal readonly record struct TopicAnswer(ScopeAnswer Answer, string? Address, string? Broadcast = null, string? Audience = null, string[]? Roles = null, string? Reason = null)
{
    // A broadcast, or the presence of a shared scope, follows exactly the same grant, hold, replay and revocation as the underlying permission.
    public string[] Addresses => (Broadcast, Audience) switch
    {
        (null, null) => [Address!],
        ({ } broadcast, { } audience) => [Address!, broadcast, audience],
        _ => [Address!, (Broadcast ?? Audience)!],
    };
}

/// <summary>Asks who may follow what, for the opening of a stream, for a question without a stream, and every 30 seconds. Singleton.</summary>
internal sealed class TopicQuestions(IJobAccess jobs, IAccessControl access, Registrations registrations, IRedactor redactor, ILogger<TopicQuestions> logger)
{
    private readonly bool _broadcasts = registrations.Messages.Values.Any(message => message.IsBroadcast && message.Delivery is LiveDelivery.AllTabs);
    private readonly bool _audiences = registrations.Messages.Values.Any(message => message.Scopes.Count == 0 && (!message.IsBroadcast || message.Delivery is LiveDelivery.OneActiveTab));
    private readonly HashSet<string> _audienceScopes = registrations.Messages.Values.SelectMany(message => message.Scopes)
        .Concat(registrations.States.Values.Where(state => state.Scope is not null).Select(state => state.Scope!.Name)).ToHashSet(StringComparer.Ordinal);

    /// <summary>A scoped audience has its own hold position. A temporary contact lookup failure must not hold ordinary scope events.</summary>
    public IEnumerable<FollowedTopic> TopicsOf(IEnumerable<Question> questions)
    {
        foreach (var question in questions)
        {
            yield return new FollowedTopic(question);
            if (question.Scope is { Shown: null } scope && _audienceScopes.Contains(scope.Name)) yield return new FollowedTopic(question) { IsAudience = true };
        }
    }

    /// <summary>Together with the time between two checks this is the promise that access ends within 60 seconds.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

    /// <summary>False for a contact that was deactivated, whatever it follows.</summary>
    internal static readonly DataRules SignedIn = new()
    {
        Label = "events", Rule = Rule.SignedIn(), Target = TargetKind.None, Reason = "Messages to the contact itself.",
    };

    /// <summary>
    /// One answer for each question. Never throws, except when <paramref name="cancellationToken"/> ends: an outage, a mistake and an answer that
    /// takes longer than <paramref name="limit"/> are <see cref="ScopeAnswer.Unknown"/>.
    /// </summary>
    /// <param name="call">Of the receiver, on its own site.</param>
    /// <param name="questions">Without repetitions. Jobs that a scope shows only together with the scope.</param>
    /// <param name="limit">For all of them together.</param>
    /// <param name="cancellationToken">Nobody needs the answer any more.</param>
    /// <param name="withReasons">Also say why a scope is refused.</param>
    public async Task<IReadOnlyDictionary<Question, TopicAnswer>> AskAsync(
        CallState call, IReadOnlyCollection<Question> questions, TimeSpan limit, CancellationToken cancellationToken, bool withReasons = false)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        end.CancelAfter(limit);
        List<Question> jobIds = [.. questions.Where(question => question.Job != Guid.Empty)];
        List<Question> scopes = [.. questions.Where(question => question.Scope is not null)];
        List<Question> contact = [.. questions.Where(question => question == Question.AboutContact)];
        var answers = await Task.WhenAll(
            AskAsync(jobIds, token => AskJobsAsync(call, jobIds, token), end.Token),
            AskAsync(scopes, token => AskScopesAsync(call, scopes, withReasons, token), end.Token),
            AskAsync(contact, token => AskContactAsync(call, token), end.Token));
        cancellationToken.ThrowIfCancellationRequested();
        var all = answers.SelectMany(part => part).ToDictionary();
        // The rule of a job is asked in addition to the one of the scope.
        foreach (var question in scopes)
        {
            if (question.Scope!.Shown is { } shown && all[Question.AboutScope(shown.Scope, question.Key)] is { Answer: not ScopeAnswer.Allowed } answer) all[question] = answer;
        }

        return all;
    }

    private async Task<IEnumerable<KeyValuePair<Question, TopicAnswer>>> AskAsync(
        List<Question> questions, Func<CancellationToken, Task<IEnumerable<TopicAnswer>>> ask, CancellationToken cancellationToken)
    {
        if (questions.Count == 0) return [];
        try
        {
            // With WaitAsync, because a rule of the consumer can ignore its token.
            return questions.Zip(await ask(cancellationToken).WaitAsync(cancellationToken), KeyValuePair.Create);
        }
        catch (Exception exception)
        {
            if (exception is not (OperationCanceledException or PortaqorException { Code: ErrorCode.Unavailable })) EchoLog.CheckFailed(logger, redactor.Describe(exception));
            return questions.Select(question => KeyValuePair.Create(question, new TopicAnswer(ScopeAnswer.Unknown, null, Reason: exception is PortaqorException ? exception.Message : "The rules did not answer in time.")));
        }
    }

    private async Task<IEnumerable<TopicAnswer>> AskJobsAsync(CallState call, List<Question> questions, CancellationToken cancellationToken)
    {
        var answers = await jobs.DecideManyAsync(call, [.. questions.Select(question => question.Job)], MaxAge, cancellationToken);
        return questions.Zip(answers, (question, answer) => answer is (ScopeAnswer.Allowed, { } site)
            ? new TopicAnswer(ScopeAnswer.Allowed, Topics.Job(site, question.Job), call.IsPublic && _broadcasts ? Topics.Broadcast(call.Site) : null)
            : answer.Answer is ScopeAnswer.Unknown ? new TopicAnswer(ScopeAnswer.Unknown, null, Reason: "It cannot be checked now who may watch the job.")
            : new TopicAnswer(ScopeAnswer.Refused, null, Reason: "The job is gone, or its rule does not let this caller watch it."));
    }

    private async Task<IEnumerable<TopicAnswer>> AskScopesAsync(CallState call, List<Question> questions, bool withReasons, CancellationToken cancellationToken)
    {
        // Only the repeated check of an open stream tells staff why. A page can ask for any scope when it opens one.
        var reasons = withReasons ? new string?[questions.Count] : null;
        var answers = await access.DecideScopesAsync(call, [.. questions.Select(question => (question.Scope!, question.Key))], MaxAge, reasons, cancellationToken);
        return questions.Select((question, index) => new TopicAnswer(answers[index], AddressOf(call.Site, question), PresenceOf(call.Site, question), Reason: reasons?[index]));
    }

    private async Task<IEnumerable<TopicAnswer>> AskContactAsync(CallState call, CancellationToken cancellationToken)
    {
        var decision = await access.DecideAsync(new AccessRequest { Call = call, Rules = SignedIn, MaxAge = MaxAge }, cancellationToken);
        return [new TopicAnswer(decision.IsAllowed ? ScopeAnswer.Allowed : ScopeAnswer.Refused, Topics.Contact(call.Site, call.Originator.ContactId!.Value),
            _broadcasts ? Topics.Broadcast(call.Site) : null, _audiences ? Topics.Audience(call.Site) : null,
            decision.IsAllowed && (_audiences || _audienceScopes.Count > 0) ? [.. decision.Authorization.Roles] : null, decision.Reason)];
    }

    private static string? PresenceOf(SiteRuntime site, Question question) =>
        question.Scope is { AnnouncesPresence: true, SharedWith.Count: > 0 } scope ? Topics.Presence(site, scope.Name, question.Key) : null;

    private static string AddressOf(SiteRuntime site, Question question) => question.Scope!.Shown is not null ? Topics.Shown(site, question.Scope, question.Key) :
        Topics.Scope(site, question.Scope!.SharedWith.Count > 0, question.Scope.Name, question.Key);
}
