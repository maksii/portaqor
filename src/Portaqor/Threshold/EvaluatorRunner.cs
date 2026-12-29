using Microsoft.Extensions.Logging;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Scry;
using static Portaqor.Threshold.RuleAnswer;

namespace Portaqor.Threshold;

/// <summary>
/// Asks evaluators of the consumer, with a time limit. Every answer that does not fit the question denies, and no answer is kept.
/// </summary>
internal sealed partial class EvaluatorRunner(PortaqorSettings settings, IRedactor redactor, TimeProvider time, ILogger<EvaluatorRunner> logger)
{
    /// <summary>An evaluator that allows more rows is refused.</summary>
    public const int MostIds = 500;

    // Without it Task.Run reports a missing task as cancelled, which looks like an answer that comes too late.
    private static readonly Task<AccessAnswer> NoTask = Task.FromResult<AccessAnswer>(null!);

    private readonly TimeSpan _limit = settings.Limits.Evaluator;

    /// <remarks><c>key</c>: Primary key of the table in question.</remarks>
    public async Task<RuleAnswer> AskAsync(CustomRule rule, RuleQuestion question, string? key, RuleAdvice? advice, CancellationToken cancellationToken)
    {
        var name = rule.Evaluator.Name;
        RuleAnswer answer;
        using (var limit = new CancellationTokenSource(_limit, time))
        using (var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token))
        {
            try
            {
                var target = question.Table is null
                    ? new QuestionTarget(ScopeKey: question.ScopeKey, Input: question.Input)
                    : new QuestionTarget(question.Table, question.Privileges, question.RecordId, question.Parent, Input: question.Input,
                        Changes: question.Changes?.ToDictionary(entry => entry.Key, entry => WriteRules.CopyValue(entry.Value), StringComparer.Ordinal));
                var asked = new AccessQuestion(question.Call, target, advice, question.Caller.RoleNames);
                // On a thread of its own: code that blocks before its first await would otherwise hold the time limit too.
                var token = both.Token;
                var running = Task.Run(() => rule.Create(question.Call.Services).EvaluateAsync(asked, token) ?? NoTask, token);
                _ = running.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                var result = await running.WaitAsync(token);
                answer = result?.Kind is AccessAnswerKind.FollowRule && advice is not null
                    ? Follow
                    : Judge(result, question, name, key);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                var isOurLimit = limit.IsCancellationRequested;
                // Also a time limit of its own that ran out.
                var isLate = isOurLimit || exception is TimeoutException or OperationCanceledException;
                // No answer is not a refusal: nothing is allowed, but the caller may ask again and an open scope stays until somebody can tell.
                question.Evaluations.Outage = exception switch
                {
                    PortaqorException { Code: ErrorCode.Unavailable or ErrorCode.Limited } outage => outage,
                    _ when isLate => new PortaqorException(ErrorCode.Unavailable, $"{name} did not answer in time.", exception),
                    _ => question.Evaluations.Outage,
                };
                LogFailed(logger, name, isOurLimit ? $"no answer within {_limit.TotalSeconds:0.###} s" : redactor.Describe(exception));
                answer = Refuse(isLate ? $"{name} did not answer in time." : $"{name} failed.");
            }
        }

        // An answer after the end of the call counts for nothing.
        cancellationToken.ThrowIfCancellationRequested();
        question.Evaluations.Add(rule, answer);
        return answer;
    }

    private RuleAnswer Judge(AccessAnswer? answer, RuleQuestion question, string name, string? key)
    {
        if (answer is null) return Wrong("no answer at all");
        if (answer.Kind is AccessAnswerKind.Deny) return Refuse($"{name} denies: {redactor.Redact(answer.Reason ?? "no reason given")}");
        if (answer.RecordIds.Contains(Guid.Empty)) return Wrong("an empty ID");
        if (answer.RecordIds.Count > MostIds) return Wrong($"more than {MostIds} IDs");
        if (question.Table is null || key is null || question.Kind is TargetKind.Create) return answer.Kind is AccessAnswerKind.Allow ? Yes : Wrong($"{answer.Kind} instead of Allow");
        return (question.Kind, answer.Kind) switch
        {
            (TargetKind.Record, AccessAnswerKind.Allow) => Rows(RowPredicate.Equal(key, question.RecordId!.Value), name),
            (TargetKind.Record, AccessAnswerKind.AllowOnly) =>
                answer.RecordIds.Contains(question.RecordId!.Value) ? Rows(RowPredicate.Equal(key, question.RecordId.Value), name) : Refuse($"{name} does not name this row."),
            (TargetKind.FoundRecord, AccessAnswerKind.AllowOnly) when answer.RecordIds.Count > 1 => Wrong("several rows where one is needed"),
            (TargetKind.FoundRecord or TargetKind.List, AccessAnswerKind.AllowOnly) => Rows(RowPredicate.In(key, [.. answer.RecordIds.Distinct().Select(id => (object)id)]), $"{name} names no row."),
            (TargetKind.List, AccessAnswerKind.AllowAll) => Yes,
            _ => Wrong($"{answer.Kind} for {question.Kind}"),
        };

        RuleAnswer Wrong(string what)
        {
            LogFailed(logger, name, what);
            return Refuse($"{name} gave {what}.");
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The evaluator {Evaluator} counts as refused: {Reason}")]
    private static partial void LogFailed(ILogger logger, string evaluator, string reason);
}
