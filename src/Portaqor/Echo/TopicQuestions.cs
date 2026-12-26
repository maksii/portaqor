using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Scry;
using Portaqor.Threshold;
using Portaqor.Traverse;

namespace Portaqor.Echo;

/// <summary>The answer about one topic, with its address when it is allowed.</summary>
internal readonly record struct TopicAnswer(ScopeAnswer Answer, string? Address);

/// <summary>Asks who may follow what, for the opening of a stream, for a question without a stream, and every 30 seconds. Singleton.</summary>
internal sealed class TopicQuestions(IJobAccess jobs, IAccessControl access, IRedactor redactor, ILogger<TopicQuestions> logger)
{
    /// <summary>Together with the time between two checks this is the promise that access ends within 60 seconds.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

    /// <summary>False for a contact that was deactivated, whatever it follows.</summary>
    private static readonly DataRules SignedIn = new()
    {
        Label = "events", Rule = Rule.SignedIn(), Target = TargetKind.None, Reason = "Messages to the contact itself.",
    };

    /// <summary>
    /// One answer for each question. Never throws, except when <paramref name="cancellationToken"/> ends: an outage, a mistake and an answer that
    /// takes longer than <paramref name="limit"/> are <see cref="ScopeAnswer.Unknown"/>.
    /// </summary>
    /// <param name="call">Of the receiver, on its own site.</param>
    /// <param name="questions">Without repetitions.</param>
    /// <param name="limit">For all of them together.</param>
    /// <param name="cancellationToken">Nobody needs the answer any more.</param>
    public async Task<IReadOnlyDictionary<Question, TopicAnswer>> AskAsync(
        CallState call, IReadOnlyCollection<Question> questions, TimeSpan limit, CancellationToken cancellationToken)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        end.CancelAfter(limit);
        List<Question> jobIds = [.. questions.Where(question => question.Job != Guid.Empty)];
        List<Question> scopes = [.. questions.Where(question => question.Scope is not null)];
        List<Question> contact = [.. questions.Where(question => question == Question.AboutContact)];
        var answers = await Task.WhenAll(
            AskAsync(jobIds, token => AskJobsAsync(call, jobIds, token), end.Token),
            AskAsync(scopes, token => AskScopesAsync(call, scopes, token), end.Token),
            AskAsync(contact, token => AskContactAsync(call, token), end.Token));
        cancellationToken.ThrowIfCancellationRequested();
        return answers.SelectMany(part => part).ToDictionary();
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
            return questions.Select(question => KeyValuePair.Create(question, new TopicAnswer(ScopeAnswer.Unknown, null)));
        }
    }

    private async Task<IEnumerable<TopicAnswer>> AskJobsAsync(CallState call, List<Question> questions, CancellationToken cancellationToken)
    {
        var answers = await jobs.DecideManyAsync(call, [.. questions.Select(question => question.Job)], MaxAge, cancellationToken);
        return questions.Zip(answers, (question, answer) => answer is (ScopeAnswer.Allowed, { } site)
            ? new TopicAnswer(ScopeAnswer.Allowed, Topics.Job(site, question.Job))
            : new TopicAnswer(answer.Answer is ScopeAnswer.Unknown ? ScopeAnswer.Unknown : ScopeAnswer.Refused, null));
    }

    private async Task<IEnumerable<TopicAnswer>> AskScopesAsync(CallState call, List<Question> questions, CancellationToken cancellationToken)
    {
        var answers = await access.DecideScopesAsync(call, [.. questions.Select(question => (question.Scope!, question.Key))], MaxAge, cancellationToken);
        return questions.Zip(answers, (question, answer) => new TopicAnswer(answer, AddressOf(call.Site, question)));
    }

    private async Task<IEnumerable<TopicAnswer>> AskContactAsync(CallState call, CancellationToken cancellationToken)
    {
        var decision = await access.DecideAsync(new AccessRequest { Call = call, Rules = SignedIn, MaxAge = MaxAge }, cancellationToken);
        return [new TopicAnswer(decision.IsAllowed ? ScopeAnswer.Allowed : ScopeAnswer.Refused, Topics.Contact(call.Site, call.Originator.ContactId!.Value))];
    }

    private static string AddressOf(SiteRuntime site, Question question) =>
        Topics.Scope(site, question.Scope!.SharedWith.Count > 0, question.Scope.Name, question.Key);
}
