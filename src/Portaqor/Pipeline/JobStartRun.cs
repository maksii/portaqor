using Microsoft.AspNetCore.Http;
using Portaqor.Definitions;
using Portaqor.Files;
using Portaqor.Storage;
using Portaqor.Traverse;
using Portaqor.Vestige;

namespace Portaqor.Pipeline;

/// <summary>One request that starts a job. Its whole effect is in the database, so key, job and audit are one unit of work.</summary>
internal sealed class JobStartRun(PageServices services, PageCaller caller, JobDefinition job) : PageRun(services, caller, job)
{
    private StoredFile? _file;

    /// <param name="aborted">The page is gone. Then nothing is started that is not on its way already.</param>
    public async Task RunAsync(CancellationToken aborted)
    {
        // The limit of the registration is for one attempt of the job, not for this request.
        var time = job.Public is { } rule ? TimeSpan.FromSeconds(rule.Limits.Seconds) : Services.Settings.Limits.Duration;
        // The file of a contact takes as long as it takes. Its size, the slowest speed and the page itself limit it.
        if (job.File is not null && job.Public is null) time = TimeSpan.FromMinutes(10);
        using var limit = Limit(time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, aborted);
        var isStarted = false;
        var isUnknown = false;
        try
        {
            var input = await Caller.ReadAsync(job.Input, either.Token);
            var hash = job.Input.Hash(input);
            Key = Services.Keys.Read(Caller, Content($"{job.Label} {job.Version}", hash));
            if (await PassPublicStepsAsync(input, time, either.Token) is { } known)
            {
                if (known.FileHash is { } first) await VerifyUploadAsync(first, either.Token);
                await WriteAsync(known);
                return;
            }

            Call.Allow(await DecideAsync(input, either.Token));
            LogInput(input);
            if (job.File is not null)
            {
                // Assigned inside: a file that is stored is deleted when the call fails afterwards.
                await UploadAsync(either.Token);
                // A visitor has claimed the key before his file was read, so there the hash is stored beside the content.
                if (!HasClaimed) Key = Key with { Content = Content($"{job.Label} {job.Version}", hash, _file!.Hash, System.Text.Encoding.UTF8.GetBytes(_file.Name)) };
            }

            var answer = await StartAsync(JobStart.For(Call, job, input, _file?.Id) with { CheckLimit = true }, time, either.Token);
            isStarted = answer.IsNew;
            await WriteAsync(answer.Stored);
        }
        catch (OperationCanceledException exception) when (limit.IsCancellationRequested)
        {
            throw new PortaqorException(ErrorCode.Unavailable, "The time limit was reached before the job was stored.", exception);
        }
        catch (CommitUnknownException exception)
        {
            isUnknown = true;
            // Everything is stored together with the key. So the page can send the same again: it gets this job, or starts it then.
            throw new PortaqorException(ErrorCode.Unavailable, "PostgreSQL did not confirm the start of a job.", exception);
        }
        finally
        {
            if (!isStarted) await ReleaseAsync(isUnknown);
        }
    }

    private async Task ReleaseAsync(bool isUnknown)
    {
        // Harmless when the job is stored after all: the key is finished then.
        if (HasClaimed) await Services.Keys.FailedAsync(Call, Key!);
        // An unconfirmed job may need its file. Without a job the file is deleted after an hour.
        if (_file is not null && !isUnknown) await Services.Files.DeleteAsync(_file.Id, CancellationToken.None);
    }

    private async Task VerifyUploadAsync(byte[] expected, CancellationToken cancellationToken)
    {
        await UploadAsync(cancellationToken);
        if (!Key!.Matches(expected, _file!.Hash)) throw new PortaqorException(ErrorCode.KeyReused, "The request key was used with another file.");
    }

    private Task UploadAsync(CancellationToken cancellationToken) =>
        Caller.UploadAsync(async () => _file = await StoreAsync(cancellationToken));

    private async Task<StoredFile> StoreAsync(CancellationToken cancellationToken)
    {
        var part = await Caller.OpenFileAsync(cancellationToken);
        return await Services.Files.StoreAsync(Call, job.File!, part.Name, part.ContentType, part.Content, cancellationToken);
    }

    /// <returns>The answer of this call, or the stored one of the first call with this key.</returns>
    private async Task<(StoredAnswer Stored, bool IsNew)> StartAsync(JobStart start, TimeSpan limit, CancellationToken cancellationToken)
    {
        if (start.Lock is { } wanted) await Services.Locks.PrepareAsync(Call, job, wanted, isInHandler: false, cancellationToken);
        while (true)
        {
            if (await TryStartAsync(start, limit, cancellationToken) is { } result) return result;
        }
    }

    private async Task<(StoredAnswer Stored, bool IsNew)?> TryStartAsync(JobStart start, TimeSpan limit, CancellationToken cancellationToken)
    {
        // Before the commit, so that a contact with the largest number of unfinished jobs still gets the one that exists.
        var existing = await FindExistingAsync(start, cancellationToken);
        if (existing is { MayReuse: false }) return (await ReplayOrRefuseAsync(limit, cancellationToken), false);
        var answer = new StoredAnswer(
            existing is null ? StatusCodes.Status202Accepted : StatusCodes.Status200OK, null, existing?.Id ?? start.Id, FileHash: HasClaimed ? _file?.Hash : null);
        var work = Services.Units.Begin();
        if (HasClaimed) Services.Keys.Finish(work, Key!, answer);
        else Services.Keys.ClaimAndFinish(work, Call, Key!, answer);
        if (existing is null) AddStart(work, start);
        try
        {
            await Call.CommitAsync(work, cancellationToken);
            return (answer, existing is null);
        }
        catch (KeyTakenException) when (!HasClaimed)
        {
            if (await Services.Keys.ClaimAsync(Call, Key!, limit, null, cancellationToken) is { } stored) return (stored, false);
            // The first call has given the key back in between, and now it belongs to this one.
            HasClaimed = true;
        }
        catch (PortaqorException exception) when (start.SingleKey is not null && exception.Code is ErrorCode.Conflict or ErrorCode.Limited)
        {
            // Another start was faster: the unique index refused this one, or the other job was the last one that the limit allows. With that job the
            // loop decides again. Without it a limit is a limit.
            if (!DatabaseErrors.IsSecondJob(exception) && await FindExistingAsync(start, cancellationToken) is null) throw;
        }

        return null;
    }

    private async Task<StoredAnswer> ReplayOrRefuseAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        // A repeated request gets its first answer, whatever runs now.
        if (!HasClaimed && await Services.Keys.ClaimAsync(Call, Key!, limit, null, cancellationToken) is { } first) return first;
        HasClaimed = true;
        throw new PortaqorException(ErrorCode.Conflict, $"{job.Label} runs already for this key of OneAtATime.");
    }

    private void AddStart(UnitOfWork work, JobStart start)
    {
        Services.Jobs.Add(work, start);
        if (_file is not null) Services.Files.Attach(work, _file.Id, start.Id);
        var entry = AuditEntry.For(Call) with { JobId = start.Id, IsStart = true };
        Services.Audit.AddComplete(work, entry, AuditOutcome.Succeeded, Call.AuditNotes);
    }

    private async Task<(Guid Id, bool MayReuse)?> FindExistingAsync(JobStart start, CancellationToken cancellationToken) => start.SingleKey is not null
        ? await Services.JobAccess.FindSingleAsync(Call, start, _file, job.MaxDecisionAge, cancellationToken)
        : null;
}
