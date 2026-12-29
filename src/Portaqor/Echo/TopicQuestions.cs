using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Scry;
using Portaqor.Threshold;
using Portaqor.Traverse;

namespace Portaqor.Echo;

/// <summary>The answer about one topic, with its address when it is allowed. The reason of another answer is only for staff.</summary>
internal readonly record struct TopicAnswer(ScopeAnswer Answer, string? Address, string? Broadcast = null, string? Audience = null, string[]? Roles = null, string? Reason = null, long? RecheckAt = null, long Version = 0)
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
internal sealed class TopicQuestions(IJobAccess jobs, IAccessControl access, AccessFacts facts, Registrations registrations, PortaqorSettings settings, IRedactor redactor, ILogger<TopicQuestions> logger)
{
    private readonly bool _broadcasts = registrations.Messages.Values.Any(message => message.IsBroadcast && message.Delivery is LiveDelivery.AllTabs);
    private readonly bool _audiences = registrations.Messages.Values.Any(message => message.Scopes.Count == 0 && !message.IncludeVisitors);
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

    // Default streams keep the 60-second revocation bound, including the time until their next check.
    private readonly TimeSpan _maxAge = TimeSpan.FromTicks(Math.Min(settings.MaxDecisionAge.Ticks, (settings.Live.MaxDecisionAge ?? LiveStreams.MostAge).Ticks));

    /// <summary>Only a positive scope grant with its own future deadline may skip this round.</summary>
    public Task<IReadOnlyDictionary<Question, TopicAnswer>> RecheckAsync(
        CallState call, LiveStreams streams, Receiver receiver, TimeSpan limit, CancellationToken cancellationToken)
    {
        var answers = new Dictionary<Question, TopicAnswer>();
        return CheckAsync(call, streams.QuestionsOf(receiver, answers), limit, false, answers, cancellationToken);
    }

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
    public Task<IReadOnlyDictionary<Question, TopicAnswer>> AskAsync(
        CallState call, IReadOnlyCollection<Question> questions, TimeSpan limit, CancellationToken cancellationToken, bool withReasons = false) =>
        CheckAsync(call, questions, limit, withReasons, new Dictionary<Question, TopicAnswer>(questions.Count), cancellationToken);

    private async Task<IReadOnlyDictionary<Question, TopicAnswer>> CheckAsync(
        CallState call, IReadOnlyCollection<Question> questions, TimeSpan limit, bool withReasons,
        Dictionary<Question, TopicAnswer> answers, CancellationToken cancellationToken)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        end.CancelAfter(limit);
        var due = new Checks(_maxAge);
        foreach (var question in questions) due.Add(question, answers);

        // Start all independent checks before waiting. Only this method writes answers, even when a rule times out.
        var jobsTask = due.Jobs.Count == 0 ? null : AskAsync(due.Jobs, token => AskJobsAsync(call, due.Jobs, token), end.Token);
        var scopesTask = due.Scopes.Count == 0 ? null : AskAsync(due.Scopes, token => AskScopesAsync(call, due.Scopes, withReasons, token), end.Token);
        if (due.Contact) answers[Question.AboutContact] = await AskContactAsync(call, due.ContactAge, end.Token);
        if (jobsTask is not null) Add(answers, await jobsTask);
        if (scopesTask is not null) Add(answers, await scopesTask);
        cancellationToken.ThrowIfCancellationRequested();
        // The rule of a job is asked in addition to the one of the scope.
        foreach (var question in due.Scopes)
        {
            if (question.Scope!.Shown is { } shown && answers[Question.AboutScope(shown.Scope, question.Key)] is { Answer: not ScopeAnswer.Allowed } answer) answers[question] = answer;
        }

        return answers;

        static void Add(Dictionary<Question, TopicAnswer> all, IEnumerable<KeyValuePair<Question, TopicAnswer>> results)
        {
            foreach (var (question, answer) in results) all[question] = answer;
        }
    }

    private sealed class Checks(TimeSpan age)
    {
        public List<Question> Jobs { get; } = [];
        public List<Question> Scopes { get; } = [];
        public bool Contact { get; private set; }
        public TimeSpan ContactAge { get; private set; } = age;

        public void Add(Question question, Dictionary<Question, TopicAnswer> answers)
        {
            if (question.Job != Guid.Empty) Jobs.Add(question);
            else if (question.Scope is { } scope)
            {
                // Even a scope whose rule is not due yet can require fresher contact and role information.
                if (scope.MaxDecisionAge is { } own && own < ContactAge) ContactAge = own;
                if (!answers.TryGetValue(question, out var saved) || saved.RecheckAt is null) Scopes.Add(question);
            }
            else Contact = true;
        }
    }

    private async Task<IEnumerable<KeyValuePair<Question, TopicAnswer>>> AskAsync(
        List<Question> questions, Func<CancellationToken, Task<IEnumerable<TopicAnswer>>> ask, CancellationToken cancellationToken)
    {
        try
        {
            // With WaitAsync, because a rule of the consumer can ignore its token.
            return questions.Zip(await ask(cancellationToken).WaitAsync(cancellationToken), KeyValuePair.Create);
        }
        catch (Exception exception)
        {
            var answer = Unknown(exception);
            return questions.Select(question => KeyValuePair.Create(question, answer));
        }
    }

    private TopicAnswer Unknown(Exception exception)
    {
        if (exception is not (OperationCanceledException or PortaqorException { Code: ErrorCode.Unavailable })) EchoLog.CheckFailed(logger, redactor.Describe(exception));
        return new TopicAnswer(ScopeAnswer.Unknown, null, Reason: exception is PortaqorException ? exception.Message : "The rules did not answer in time.");
    }

    private async Task<IEnumerable<TopicAnswer>> AskJobsAsync(CallState call, List<Question> questions, CancellationToken cancellationToken)
    {
        var answers = await jobs.DecideManyAsync(call, [.. questions.Select(question => question.Job)], _maxAge, cancellationToken);
        return questions.Zip(answers, (question, answer) => answer is (ScopeAnswer.Allowed, { } site)
            ? new TopicAnswer(ScopeAnswer.Allowed, Topics.Job(site, question.Job), call.IsPublic && _broadcasts ? Topics.Broadcast(call.Site) : null)
            : answer.Answer is ScopeAnswer.Unknown ? new TopicAnswer(ScopeAnswer.Unknown, null, Reason: "It cannot be checked now who may watch the job.")
            : new TopicAnswer(ScopeAnswer.Refused, null, Reason: "The job is gone, or its rule does not let this caller watch it."));
    }

    private async Task<IEnumerable<TopicAnswer>> AskScopesAsync(CallState call, List<Question> questions, bool withReasons, CancellationToken cancellationToken)
    {
        var version = facts.Changes?.Version ?? 0;
        var results = new TopicAnswer[questions.Count];
        if (questions.Count == 1)
        {
            var question = questions[0];
            var reasons = withReasons ? new string?[1] : null;
            var answers = await access.DecideScopesAsync(call, [(question.Scope!, question.Key)], Age(question.Scope!), reasons, cancellationToken);
            results[0] = new TopicAnswer(answers[0], AddressOf(call.Site, question), PresenceOf(call.Site, question), Reason: reasons?[0], Version: version);
            return results;
        }

        foreach (var group in Enumerable.Range(0, questions.Count).GroupBy(i => Age(questions[i].Scope!)))
        {
            var indexes = group.ToArray();
            var reasons = withReasons ? new string?[indexes.Length] : null;
            var answers = await access.DecideScopesAsync(call, [.. indexes.Select(i => (questions[i].Scope!, questions[i].Key))], group.Key, reasons, cancellationToken);
            foreach (var (index, i) in indexes.Index())
            {
                var question = questions[i];
                results[i] = new TopicAnswer(answers[index], AddressOf(call.Site, question), PresenceOf(call.Site, question), Reason: reasons?[index], Version: version);
            }
        }

        return results;
    }

    private TimeSpan Age(ScopeDefinition scope)
    {
        var age = scope.MaxDecisionAge is { } own && (scope.Shown is null || own < _maxAge) ? own : _maxAge;
        return settings.Live.MaxDecisionAge is { } limit && limit < age ? limit : age;
    }

    private async Task<TopicAnswer> AskContactAsync(CallState call, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        try
        {
            var decision = await access.DecideAsync(new AccessRequest { Call = call, Rules = SignedIn, MaxAge = maxAge }, cancellationToken).WaitAsync(cancellationToken);
            return new TopicAnswer(decision.IsAllowed ? ScopeAnswer.Allowed : ScopeAnswer.Refused, Topics.Contact(call.Site, call.Originator.ContactId!.Value),
                _broadcasts ? Topics.Broadcast(call.Site) : null, _audiences ? Topics.Audience(call.Site) : null,
                decision.IsAllowed && (_audiences || _audienceScopes.Count > 0) ? [.. decision.Authorization.Roles] : null, decision.Reason);
        }
        catch (Exception exception)
        {
            return Unknown(exception);
        }
    }

    private static string? PresenceOf(SiteRuntime site, Question question) =>
        question.Scope is { AnnouncesPresence: true, SharedWith.Count: > 0 } scope ? Topics.Presence(site, scope.Name, question.Key) : null;

    private static string AddressOf(SiteRuntime site, Question question) => question.Scope!.Shown is not null ? Topics.Shown(site, question.Scope, question.Key) :
        Topics.Scope(site, question.Scope!.SharedWith.Count > 0, question.Scope.Name, question.Key);
}
