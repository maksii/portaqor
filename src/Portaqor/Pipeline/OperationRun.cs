using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Files;
using Portaqor.Storage;
using Portaqor.Tether;
using Portaqor.Traverse;
using Portaqor.Vestige;

namespace Portaqor.Pipeline;

/// <summary>One call of an operation.</summary>
internal sealed partial class OperationRun(PageServices services, PageCaller caller, OperationDefinition operation) : PageRun(services, caller, operation)
{
    /// <summary>What a handler gets to end by itself after it was told to stop.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(2);

    private IReceivedFile? _file;
    private AuditEntry? _intention;
    private Stage _stage;
    private WorkLock? _lock;

    /// <summary>The handler goes on although nobody waits for it any more, so its lock must stay until the time in it.</summary>
    private bool _isLeftAlone;

    /// <summary>How far the call is. It decides what a failure means.</summary>
    private enum Stage
    {
        /// <summary>Nothing can have happened yet.</summary>
        Before,
        Handler,
        Commit,

        /// <summary>Only the answer is still to be written.</summary>
        Done,
    }

    /// <param name="aborted">
    /// The page is gone. That ends a question. Work that can change something goes on, because the page asks again with the same key and then gets the
    /// answer.
    /// </param>
    public async Task RunAsync(CancellationToken aborted)
    {
        using var limit = Limit(operation.TimeLimit);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, aborted);
        try
        {
            await RunAsync(either.Token, operation.ReadOnly ? either.Token : limit.Token);
        }
        catch (Exception exception) when (_stage is not Stage.Done)
        {
            Call.Gate.Close(Over);
            var failure = Meaning(exception, limit.IsCancellationRequested);
            await CleanUpAsync(failure);
            if (failure == exception) throw;
            throw failure;
        }
        finally
        {
            Call.Gate.Close(Over);
            if (_file is not null) await _file.DisposeAsync();
        }
    }

    /// <param name="asking">For everything before the handler.</param>
    /// <param name="working">For the handler.</param>
    private async Task RunAsync(CancellationToken asking, CancellationToken working)
    {
        var input = await Caller.ReadAsync(operation.Input, asking);
        // Read before anything is decided, so that a call without a key gets the same answer for every record.
        if (!operation.ReadOnly) Key = Services.Keys.Read(Caller, Content(operation.Label, operation.Input.Hash(input)));
        if (await PassPublicStepsAsync(input, operation.TimeLimit, asking) is { } known)
        {
            await RepeatAsync(known, asking);
            return;
        }

        var decision = await DecideAsync(input, asking);
        if (decision is { IsAllowed: false, NoRow: true } && Key is not null && !HasClaimed && await Services.Keys.FindAsync(Call, Key, asking) is { RecordDeleted: true } deleted)
        {
            // The first call has deleted the row, so nobody can pass its check again.
            await RepeatAsync(deleted with { Result = null }, asking);
            return;
        }

        Call.Allow(decision);
        LogInput(input);
        if (operation.File is not null) await ReceiveAsync(asking);
        if (await ClaimAsync(asking) is { } stored)
        {
            await RepeatAsync(stored, asking);
            return;
        }

        if (operation.LockOf(input) is { } wanted) await TakeLockAsync(input, wanted, asking);

        // Only now: before the claim, the repetition of a successful save would be in conflict with its own result.
        if (operation.ExpectsVersion?.Invoke(input) is { Length: > 0 } version && version != Call.Row?.ETag)
            throw new PortaqorException(ErrorCode.Conflict, "The row has another version than the page has seen.");

        _stage = Stage.Handler;
        var work = operation.ReadOnly ? null : Services.Units.Begin();
        var running = work is null ? HandleAsync(input, working) : Call.InUnitOfWorkAsync(work, () => HandleAsync(input, working));
        var result = await EndAsync(running, working);
        if (!operation.ReturnsFile)
        {
            Call.Gate.Close(Over);
            var json = operation.Result.Write(result);
            await FinishAsync(work, json);
            await WriteJsonAsync(StatusCodes.Status200OK, json);
            return;
        }

        var file = result as OutgoingFile ?? throw new InvalidOperationException("The handler returned no file.");
        await using (file.Content)
        {
            await FinishAsync(work, null);
            await SendAsync(file, asking);
        }
    }

    private async Task TakeLockAsync(object input, WorkLock wanted, CancellationToken asking)
    {
        var hasWaited = await Services.Locks.TakeAsync(Call, operation, wanted, asking);
        _lock = wanted;
        // A process that was frozen notices the end of its lock before its next request, and not when a timer comes round.
        var since = Services.Time.GetTimestamp();
        Call.Gate.Check = () => Services.Time.GetElapsedTime(since) > operation.TimeLimit + Grace
            ? new PortaqorException(ErrorCode.OutcomeUnknown, "The time limit was reached, and other work can have the lock.") : null;
        // What was checked before the wait can be another row now, and the caller can have lost it.
        if (hasWaited) Call.Allow(await DecideAsync(input, asking, isFresh: true));
    }

    private Task<object?> HandleAsync(object input, CancellationToken working) => operation.Handler(ContextFactory.Create(Call), input, working);

    private Task ReceiveAsync(CancellationToken cancellationToken) => Caller.UploadAsync(async () =>
    {
        var part = await Caller.OpenFileAsync(cancellationToken);
        _file = await Services.Files.ReceiveAsync(Call, operation.File!, part.Name, part.ContentType, part.Content, cancellationToken);
        Call.SetFile(_file.File);
    });

    /// <summary>Takes the key and states the intention for the audit, together when both are needed.</summary>
    private async Task<StoredAnswer?> ClaimAsync(CancellationToken cancellationToken)
    {
        var intention = operation.AuditRequired ? AuditEntry.For(Call) : null;
        if (Key is not null && !HasClaimed)
        {
            var stored = await Services.Keys.ClaimAsync(
                Call, Key, operation.TimeLimit, intention is null ? null : work => Services.Audit.AddIntention(work, intention, Key), cancellationToken);
            HasClaimed = stored is null;
            if (stored is null) _intention = intention;
            return stored;
        }

        if (intention is not null)
        {
            var work = Services.Units.Begin();
            Services.Audit.AddIntention(work, intention, Key);
            work.VerifyWith(static (_, _) => Task.FromResult(false));
            await Call.CommitAsync(work, cancellationToken);
            _intention = intention;
        }

        return null;
    }

    /// <summary>
    /// Waits for the handler until the time limit, and a little longer so that it can end in good order. Then it is given up: whatever it still does,
    /// its context is closed.
    /// </summary>
    private async Task<object?> EndAsync(Task<object?> running, CancellationToken working)
    {
        try
        {
            return await running.WaitAsync(working);
        }
        catch (OperationCanceledException) when (!running.IsCompleted)
        {
            try
            {
                return await running.WaitAsync(Grace, Services.Time, CancellationToken.None);
            }
            catch (TimeoutException) when (!running.IsCompleted)
            {
                _isLeftAlone = true;
                // Nobody knows what it does next, with a client of its own for example.
                if (!operation.ReadOnly) Call.Effects.Begin("work after the time limit");
                throw;
            }
        }
    }

    /// <summary>Stores the answer, everything that the handler wants to store, and the audit, together.</summary>
    private async Task FinishAsync(UnitOfWork? work, byte[]? json)
    {
        _stage = Stage.Commit;
        if (work is not null) Services.Keys.Finish(work, Key!, new StoredAnswer(StatusCodes.Status200OK, operation.DiscardsResult || Call.OmitResult ? null : json, RecordDeleted: Call.RecordDeleted, FileHash: _file?.Hash));
        else if (_intention is not null)
        {
            work = Services.Units.Begin();
            // Only the outcome is in it, which is stored once: after a lost answer it can be sent again.
            work.VerifyWith(static (_, _) => Task.FromResult(false));
        }
        if (work is not null)
        {
            if (_lock is not null && Call.LockId is { } held) ExclusiveLocks.AddFree(work, Call.Site, _lock, held);
            if (_intention is { } intention) Services.Audit.AddOutcome(work, intention.Id, AuditOutcome.Succeeded, Call.AuditNotes);
            else Services.Audit.AddComplete(work, AuditEntry.For(Call), AuditOutcome.Succeeded, Call.AuditNotes);
            await Call.CommitFinalAsync(work);
        }

        _stage = Stage.Done;
    }

    /// <summary>Answers from the store. The file of the new call must be the one of the first, which only its content can tell.</summary>
    private async Task RepeatAsync(StoredAnswer stored, CancellationToken cancellationToken)
    {
        if (stored.FileHash is { } hash)
        {
            // All of the file arrives here, so the wait is the same as for a first call.
            await Caller.UploadAsync(async () =>
            {
                if (_file is null) await ReceiveAsync(cancellationToken);
                await using var content = await _file!.File.OpenReadAsync(cancellationToken);
                await content.CopyToAsync(Stream.Null, cancellationToken);
            });
            if (_file!.Hash is not { } digest || !Key!.Matches(hash, digest)) throw new PortaqorException(ErrorCode.KeyReused, "The request key was used with another file.");
        }

        _stage = Stage.Done;
        // An instance of an older version, or this one before the option, can have stored more than may be repeated now.
        await WriteAsync(operation.DiscardsResult ? stored with { Result = null } : stored);
    }

    private async Task SendAsync(OutgoingFile file, CancellationToken cancellationToken)
    {
        var response = Caller.Http.Response;
        response.ContentType = MediaTypeHeaderValue.TryParse(file.ContentType, out _) ? file.ContentType : "application/octet-stream";
        // Always a download: shown in the browser, a file could run scripts under this address.
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(file.Name);
        response.Headers.ContentDisposition = disposition.ToString();
        // For a browser that shows it all the same.
        response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        if (file.Content.CanSeek) response.ContentLength = file.Content.Length - file.Content.Position;
        // The source holds the file, or one block of it, while the page takes it.
        var content = file.Content;
        var held = content switch
        {
            MemoryStream memory => memory.Length - memory.Position,
            { CanSeek: true } => Math.Min(content.Length - content.Position, NoteFiles.BlockSize),
            _ => NoteFiles.BlockSize,
        };
        SayWhetherItRan();
        if (Caller.Http.Features.Get<AnswerBody>() is { } body && !body.TryKeep(held))
        {
            await body.RefuseAsync();
            return;
        }

        await content.CopyToAsync(response.Body, AnswerBody.Small, cancellationToken);
    }

    /// <summary>What a failure means for the page. After the time limit it does not matter how the handler took it.</summary>
    private Exception Meaning(Exception exception, bool isLate) => (_stage, exception) switch
    {
        (Stage.Before, OperationCanceledException) when isLate => new PortaqorException(ErrorCode.Unavailable, "The time limit was reached before the handler began.", exception),
        (Stage.Before, CommitUnknownException) => new PortaqorException(ErrorCode.Unavailable, "PostgreSQL did not confirm the audit entry before the work.", exception),
        (Stage.Handler, _) when isLate => operation.ReadOnly
            ? new PortaqorException(ErrorCode.Unavailable, "The time limit was reached.", exception)
            : new PortaqorException(ErrorCode.OutcomeUnknown, "The time limit was reached while the handler was running.", exception),
        // The row of the key is gone, or somebody else has finished it. Both mean that this call cannot tell what is stored.
        (Stage.Commit, KeyTakenException) => new PortaqorException(ErrorCode.OutcomeUnknown, "The request key is no longer owned by this call.", exception),
        _ => exception,
    };

    /// <summary>Frees or marks the key and completes the audit. It never throws, because the page must get the first failure.</summary>
    private async Task CleanUpAsync(Exception failure)
    {
        if (HasClaimed) await Services.Keys.FailedAsync(Call, Key!);
        if (_lock is not null && !_isLeftAlone && Call.LockId is { } held) await Services.Locks.FreeAsync(Call.Site, _lock, held);
        if (_intention is null && !Call.Effects.Possible) return;
        try
        {
            if (_stage is Stage.Commit && failure is CommitUnknownException or PortaqorException { Code: ErrorCode.Unavailable }) throw failure;
            var work = Services.Units.Begin();
            var outcome = failure is PortaqorException { Code: ErrorCode.Denied } ? AuditOutcome.Denied : AuditOutcome.Failed;
            if (_intention is { } intention) Services.Audit.AddOutcome(work, intention.Id, outcome, Call.AuditNotes);
            else Services.Audit.AddComplete(work, AuditEntry.For(Call), AuditOutcome.Failed, Call.AuditNotes);
            work.VerifyWith(static (_, _) => Task.FromResult(false));
            await Call.CommitFinalAsync(work);
        }
        catch (Exception exception)
        {
            LogNoAudit(Services.Logger, Call.Name, Call.Reference, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "{Work} failed and may have changed something, but PostgreSQL could not store this in the audit. Reference {Reference}")]
    private static partial void LogNoAudit(ILogger logger, string work, string reference, Exception exception);
}
