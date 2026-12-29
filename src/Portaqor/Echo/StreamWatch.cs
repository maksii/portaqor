using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Scry;
using Portaqor.Threshold;

namespace Portaqor.Echo;

/// <summary>
/// Looks after all open streams with one timer: <see cref="LiveStreams.Tick"/> every second, and the repeated checks of access. At the signal to
/// stop it ends them.
/// </summary>
internal sealed class StreamWatch(
    LiveStreams streams, TopicQuestions questions, IRequestJournal journal, CallFactory calls, IServiceScopeFactory scopes, IHostApplicationLifetime lifetime, PortaqorSettings settings, IRedactor redactor,
    TimeProvider time, ILogger<StreamWatch> logger) : BackgroundService
{
    /// <summary>Checks at the same time. Most answers come from memory, and Threshold asks Dataverse for many contacts together.</summary>
    private const int Parallel = 64;

    /// <summary>Lost scopes and jobs of one check that staff can read about.</summary>
    private const int MostNotes = 10;

    /// <summary>For all rules of one receiver. Its events wait meanwhile, so a slow answer delays only them.</summary>
    private static readonly TimeSpan CheckLimit = TimeSpan.FromSeconds(20);

    /// <summary>For the question why. The answer itself has been given then.</summary>
    private static readonly TimeSpan ReasonLimit = TimeSpan.FromSeconds(5);

    // Has at most one entry for each receiver, because the next check begins only after the last one.
    private readonly Channel<Receiver> _due = Channel.CreateUnbounded<Receiver>();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Workers.Api) return;
        await using var stopping = lifetime.ApplicationStopping.UnsafeRegister(static streams => ((LiveStreams)streams!).EndAll(), streams);
        await Task.WhenAll([TickAsync(stoppingToken), .. Enumerable.Range(0, Parallel).Select(_ => CheckAsync(stoppingToken))]);
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            try
            {
                foreach (var receiver in streams.Tick()) _due.Writer.TryWrite(receiver);
            }
            catch (Exception exception)
            {
                // Without the next tick nobody would check access any more.
                EchoLog.WatchFailed(logger, redactor.Describe(exception));
            }
        }
    }

    private async Task CheckAsync(CancellationToken cancellationToken)
    {
        await foreach (var receiver in _due.Reader.ReadAllAsync(cancellationToken))
        {
            try
            {
                await CheckAsync(receiver, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                EchoLog.WatchFailed(logger, redactor.Describe(exception));
            }
        }
    }

    /// <summary>Asks the rules of everything that one contact or visitor follows on one site, once for all tabs.</summary>
    private async Task CheckAsync(Receiver receiver, CancellationToken cancellationToken)
    {
        var askedAt = time.GetTimestamp();
        // Not the call of one of the streams, because that one can end meanwhile.
        await using var scope = scopes.CreateAsyncScope();
        var call = calls.Create(new CallStart
        {
            Kind = CallKind.Stream,
            Name = EventsEndpoint.Name,
            Site = receiver.Site,
            Originator = receiver.Originator,
            VisitorKeyHash = receiver.VisitorKeyHash,
            Reference = Reference.New(),
            Services = scope.ServiceProvider,
            ReadOnly = true,
        });
        using var log = call.BeginLogScope();
        var answers = await questions.AskAsync(call, streams.QuestionsOf(receiver), CheckLimit, cancellationToken);
        streams.Apply(receiver, answers, askedAt);
        await NoteAsync(call, answers, cancellationToken);
    }

    /// <summary>The page loses its events, or gets none for now. Staff can find out why by the contact, the record or the reference in the log.</summary>
    private async Task NoteAsync(CallState call, IReadOnlyDictionary<Question, TopicAnswer> answers, CancellationToken cancellationToken)
    {
        // A refusal ends the stream, whatever else is open. That of the contact itself is the reason for all others.
        var lost = answers.Where(entry => entry.Value.Answer is not ScopeAnswer.Allowed)
            .OrderBy(entry => entry.Value.Answer is ScopeAnswer.Unknown).ThenBy(entry => entry.Key != Question.AboutContact).ToList();
        if (lost.Count == 0) return;
        // Without the contact there is one reason for everything, and an outage has one cause.
        if (lost[0].Value.Answer is ScopeAnswer.Unknown || lost[0].Key == Question.AboutContact)
        {
            Note(call, lost[0].Key, lost[0].Value.Answer, lost[0].Value.Reason);
            return;
        }

        List<KeyValuePair<Question, TopicAnswer>> refused = [.. lost.Where(entry => entry.Value.Answer is ScopeAnswer.Refused).Take(MostNotes)];
        // A row that no rule reaches can need a query for each part of the rule, so this comes after the answer and only for what is told.
        var reasons = await questions.AskAsync(call, [.. refused.Select(entry => entry.Key).Where(question => question.Scope is not null)], ReasonLimit, cancellationToken, withReasons: true);
        foreach (var (question, answer) in refused)
            Note(call, question, answer.Answer, reasons.TryGetValue(question, out var explained) && explained.Answer is ScopeAnswer.Refused ? explained.Reason : answer.Reason);
    }

    private void Note(CallState call, Question question, ScopeAnswer answer, string? reason)
    {
        var isRefused = answer is ScopeAnswer.Refused;
        var (what, record) = question switch
        {
            { Scope: { } scope } => ($"The scope '{scope.Name}'", scope.Data.Table is { } table && Guid.TryParse(question.Key.Value, out var id) ? new RowReference(table, id) : null),
            { Job: var job } when job != Guid.Empty => ($"The job {job:D}", null),
            _ => ("Every topic of the contact", (RowReference?)null),
        };
        // A key that is no ID of a row can be any text of the host, so only its scope is named.
        journal.StreamLost(call, isRefused ? ErrorCode.Denied : ErrorCode.Unavailable, record, $"{what} {(isRefused ? "ended on an open page" : "is on hold on an open page")}: {reason ?? "no reason is known."}");
    }
}
