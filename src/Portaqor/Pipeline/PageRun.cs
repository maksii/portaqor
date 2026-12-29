using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Files;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.Threshold;
using Portaqor.Traverse;
using Portaqor.Vestige;

namespace Portaqor.Pipeline;

/// <summary>What the runs of page calls use. Singleton.</summary>
internal sealed record PageServices(
    PortaqorSettings Settings,
    IRequestKeys Keys,
    PublicCalls PublicCalls,
    IAccessControl Access,
    IIncomingFiles Files,
    IAuditTrail Audit,
    IJobStarter Jobs,
    IJobAccess JobAccess,
    WorkUnits Units,
    ExclusiveLocks Locks,
    IRedactor Redactor,
    TimeProvider Time,
    ILogger<PageServices> Logger);

/// <summary>What an operation and the start of a job have in common: input, public steps, decision, request key. One object for each call.</summary>
internal abstract partial class PageRun(PageServices services, PageCaller caller, CallDefinition definition)
{
    // Without it Task.Run reports a missing task as cancelled, which looks like an answer that comes too late.
    private static readonly Task<bool> NoAnswer = Task.FromResult(false);

    protected static readonly InvalidOperationException Over = new("The call is over. Await everything that a handler starts before it returns.");

    protected PageServices Services { get; } = services;

    protected PageCaller Caller { get; } = caller;

    protected CallState Call { get; } = caller.Call;

    /// <summary>Null in a read-only operation.</summary>
    protected RequestKey? Key { get; set; }

    /// <summary>This call has claimed its key and must finish or free it.</summary>
    protected bool HasClaimed { get; set; }

    /// <summary>What the key is for. The answer to another content under the same key would be a wrong one.</summary>
    protected static byte[] Content(string label, byte[] input, params ReadOnlySpan<byte[]> more) => KeyHash.Of([Encoding.UTF8.GetBytes(label), input, .. more]);

    /// <summary>
    /// Key, bot check, rule and row of a public call. Nothing for a registration that is not public. They are the same for a visitor who is signed in: only
    /// the limits before them and the owner of the key differ.
    /// </summary>
    /// <returns>The stored answer of a repeated call. Its one-time codes are used, so neither the bot check nor the rule could say yes again.</returns>
    protected async Task<StoredAnswer?> PassPublicStepsAsync(object input, TimeSpan limit, CancellationToken cancellationToken)
    {
        if (definition.Public is not { } rule) return null;
        var stored = Key is null ? null : await Services.Keys.FindAsync(Call, Key, cancellationToken);
        if (stored is null)
        {
            await Services.PublicCalls.CountReferenceAsync(Call, input, cancellationToken);
            if (Key is not null)
            {
                stored = await Services.Keys.ClaimAsync(Call, Key, limit, null, cancellationToken);
                HasClaimed = stored is null;
            }
        }

        if (stored is not null)
        {
            // A contact must still be active, even if another request finished while this one was claiming the key.
            if (!Call.IsPublic)
            {
                var active = new DataRules { Label = definition.Label, Rule = Rule.SignedIn(), Target = TargetKind.None };
                Call.Allow(await Services.Access.DecideAsync(
                    new AccessRequest { Call = Call, Rules = active, MaxAge = definition.MaxDecisionAge }, cancellationToken));
            }

            return stored;
        }

        if (rule.BotCheck is { } check) await CheckBotAsync(check, input, cancellationToken);
        return null;
    }

    /// <remarks><c>isFresh</c>: Nothing that was known before counts.</remarks>
    protected async Task<Decision> DecideAsync(object input, CancellationToken cancellationToken, bool isFresh = false)
    {
        try
        {
            var request = AccessRequest.ForStart(Call, definition, input);
            return await Services.Access.DecideAsync(isFresh ? request with { MaxAge = TimeSpan.Zero } : request, cancellationToken);
        }
        catch (Exception exception) when (definition.Public is not null && !cancellationToken.IsCancellationRequested && exception is not PortaqorException { Code: ErrorCode.Unavailable })
        {
            // A rule that fails only for rows that exist would tell which ones do.
            throw new PortaqorException(ErrorCode.Denied, "The rule failed.", exception);
        }
    }

    /// <summary>For staff who switched on details. Only the fields that the registration names.</summary>
    protected void LogInput(object input)
    {
        if (definition.Logs is not { } fields || !Call.IsDetailed) return;
        try
        {
            var text = Services.Redactor.Redact(JsonSerializer.Serialize(fields(input), PortaqorJson.Plain));
            LogFields(Services.Logger, Call.Name, text);
        }
        catch (Exception exception)
        {
            // Code of the consumer. A log entry is no reason to refuse a call.
            LogNoFields(Services.Logger, Call.Name, exception);
        }
    }

    /// <summary>Answers a repeated call with what the first one got.</summary>
    protected Task WriteAsync(StoredAnswer answer) => answer switch
    {
        { JobId: { } job } => WriteJsonAsync(answer.Status, JsonSerializer.SerializeToUtf8Bytes(new StartedJob(job, answer.Status == StatusCodes.Status200OK ? true : null), PortaqorJson.Plain)),
        { Result: { } result } => WriteJsonAsync(answer.Status, result),
        _ => ErrorMapper.WriteAlreadyDoneAsync(Caller.Http.Response, Call.Reference, CancellationToken.None),
    };

    /// <remarks>Without a token: when the page is gone, the web server throws the answer away by itself.</remarks>
    protected async Task WriteJsonAsync(int status, byte[] json)
    {
        SayWhetherItRan();
        var response = Caller.Http.Response;
        response.StatusCode = status;
        response.ContentType = "application/json";
        response.ContentLength = json.Length;
        await response.Body.WriteAsync(json, CancellationToken.None);
    }

    /// <summary>Before an answer of a result: a call with a request key is a command, and what it did is done.</summary>
    protected void SayWhetherItRan()
    {
        if (Key is not null && Caller.Http.Features.Get<AnswerBody>() is { } body) body.HasRun = true;
    }

    /// <summary>What is left of the time limit, which counts from the arrival of the request.</summary>
    protected CancellationTokenSource Limit(TimeSpan limit)
    {
        var left = limit - Call.Timings.Elapsed;
        return new CancellationTokenSource(left > TimeSpan.Zero ? left : TimeSpan.Zero, Services.Time);
    }

    private async Task CheckBotAsync(BotCheckRule check, object input, CancellationToken cancellationToken)
    {
        using var measured = Call.Timings.Measure(CallPart.Authorization);
        Exception? cause = null;
        if (check.Answer(input) is { Length: > 0 } answer)
        {
            using var time = new CancellationTokenSource(Services.Settings.Limits.Evaluator, Services.Time);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(time.Token, cancellationToken);
            try
            {
                var question = new AccessQuestion(
                    Call.ForCheck(), new QuestionTarget(definition.Data.Table, definition.Data.Named, definition.RecordId?.Invoke(input), Input: input));
                // On a thread of its own: code that blocks before its first await would otherwise hold the time limit too.
                var token = limit.Token;
                var running = Task.Run(() => check.Create(Call.Services).PassesAsync(answer, question, token) ?? NoAnswer, token);
                _ = running.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                if (await running.WaitAsync(token)) return;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // No answer is not a refusal: nobody passes, but the visitor learns that it was not about them. As for a rule, also a time limit
                // of the check itself that ran out.
                if (time.IsCancellationRequested || exception is TimeoutException or OperationCanceledException or PortaqorException { Code: ErrorCode.Unavailable or ErrorCode.Limited })
                    throw new PortaqorException(ErrorCode.Unavailable, $"The bot check {check.Type.Name} gave no answer.", exception) { NeedsNewInput = true };
                cause = exception;
            }
        }

        throw new PortaqorException(ErrorCode.Denied, $"The bot check {check.Type.Name} was not passed.", cause);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Input of {Work}: {Fields}")]
    private static partial void LogFields(ILogger logger, string work, string fields);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The fields for the log of {Work} could not be read.")]
    private static partial void LogNoFields(ILogger logger, string work, Exception exception);

    /// <summary>The answer to the start of a job. <c>Existing</c>: with <c>OneAtATime</c>, status 200 and the job that was there already. Else it is left out.</summary>
    protected sealed record StartedJob(Guid Id, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Existing);
}
