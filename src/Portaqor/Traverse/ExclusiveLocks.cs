using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>
/// Locks from <c>Exclusive</c> for operations and new jobs. A queued job gets its lock with its claim. At its end, a trigger hands the key to any
/// protected cleanup or releases it.
/// </summary>
internal sealed class ExclusiveLocks(IDatabase database, WorkUnits units, SingleJobs singles, TimeProvider time)
{
    /// <summary>What a page finds in <c>error.reason</c>.</summary>
    public const string Busy = "busy";

    /// <summary>For the end of an operation after its time limit, as for its request key.</summary>
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan FirstPause = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(1);

    /// <summary>$1 environment, $2 hash, $3 name, $4 site, $5 call, $6 time, $7 originator kind, $8 contact, $9 originator name, $10 reference.</summary>
    private const string Take = "SELECT portaqor.take_lock($1, $2, $3, $4, NULL, $5, $6, NULL, $7, $8, $9, $10)";

    /// <summary>$1 job, $2 call that hands its lock over. Nothing for a job that was not stored, or that has ended when the batch is sent again.</summary>
    private const string TakeForJob = $"""
        SELECT portaqor.require(
                   portaqor.take_lock(environment, lock_hash, lock_name, site, id, NULL, NULL, $2, originator_kind, contact_id, originator_name, reference),
                   '{DatabaseErrors.LockBusy}')
          FROM portaqor.job WHERE id = $1 AND finished_at IS NULL AND lock_hash IS NOT NULL
        """;

    /// <summary>$1 environment, $2 hash, $3 call.</summary>
    private const string Free = "DELETE FROM portaqor.exclusive_lock WHERE environment = $1 AND key_hash = $2 AND call_id = $3";

    /// <summary>$1 environment, $2 hash, $3 call that may hand over.</summary>
    private const string IsHeld = """
        SELECT EXISTS (SELECT 1 FROM portaqor.exclusive_lock
                        WHERE environment = $1 AND key_hash = $2 AND (until IS NULL OR until >= clock_timestamp()) AND call_id IS DISTINCT FROM $3)
        """;

    public static PortaqorException IsBusy(CallDefinition definition) =>
        new(ErrorCode.Conflict, $"{definition.Label}: other work holds the lock '{definition.Exclusive!.Name}' for this key.") { Reason = Busy };

    /// <summary>After the job in the same unit of work, which fails with <see cref="Busy"/> when other work has the lock.</summary>
    /// <remarks><c>from</c>: <see cref="CallState.LockId"/> of the operation that starts the job. The job goes on with its lock.</remarks>
    public static void AddTake(UnitOfWork work, Guid job, Guid? from) => work.Add(WorkPhase.Write, TakeForJob, [DbValue.Of(job), DbValue.Of(from)]);

    /// <summary>
    /// Before the job is stored. Jobs of older instances get their locks first. A handler learns here that the lock is taken, before it changes anything.
    /// </summary>
    public async Task PrepareAsync(CallState call, JobDefinition job, WorkLock wanted, bool isInHandler, CancellationToken cancellationToken)
    {
        using (call.Timings.Measure(CallPart.Database))
        {
            await singles.AdoptLocksAsync(call.Site, wanted.Name, cancellationToken);
            if (!isInHandler || job.Exclusive!.WhenBusy is WhenBusy.Queue) return;
            if (await database.QueryAsync(
                    IsHeld, [DbValue.Of(call.Site.Environment.Name), DbValue.Bytes(wanted.Hash), DbValue.Of(call.LockId)], reader => reader.GetBoolean(0), cancellationToken) is not [true]) return;
        }

        throw IsBusy(job);
    }

    /// <summary>For an operation. With <see cref="WhenBusy.Queue"/> it waits for at most half of the time limit, so that the handler has the other half.</summary>
    /// <returns>Whether it had to wait, so that the row can be another one now.</returns>
    public async Task<bool> TakeAsync(CallState call, OperationDefinition operation, WorkLock wanted, CancellationToken cancellationToken)
    {
        using var measured = call.Timings.Measure(CallPart.Database);
        await singles.AdoptLocksAsync(call.Site, wanted.Name, cancellationToken);
        var id = Guid.CreateVersion7();
        var since = time.GetTimestamp();
        var pause = FirstPause;
        var hasWaited = false;
        while (true)
        {
            var isTaken = false;
            var work = units.Begin();
            work.Add(
                WorkPhase.Write, Take,
                [
                    DbValue.Of(call.Site.Environment.Name), DbValue.Bytes(wanted.Hash), DbValue.Of(wanted.Name), DbValue.Of(call.Site.Name), DbValue.Of(id),
                    DbValue.Of(operation.TimeLimit + Margin), DbValue.Of(JobStarter.Kind(call.Originator)), DbValue.Of(call.Originator.ContactId),
                    DbValue.Of(call.Originator.Name), DbValue.Of(call.Reference),
                ],
                async (reader, token) => isTaken = await reader.ReadAsync(token) && reader.GetBoolean(0));
            // The same call can take it twice.
            work.VerifyWith(static (_, _) => Task.FromResult(false));
            try
            {
                await work.CommitAsync(cancellationToken);
            }
            catch (CommitUnknownException exception)
            {
                // Nothing has begun. If the lock was stored, it would be in the way until its time is over.
                await FreeAsync(call.Site, wanted, id);
                cancellationToken.ThrowIfCancellationRequested();
                throw new PortaqorException(ErrorCode.Unavailable, "PostgreSQL did not confirm a lock.", exception);
            }

            if (isTaken)
            {
                call.LockId = id;
                return hasWaited;
            }

            if (operation.Exclusive!.WhenBusy is not WhenBusy.Queue || time.GetElapsedTime(since) + pause > operation.TimeLimit / 2) throw IsBusy(operation);
            await Task.Delay(pause, time, cancellationToken);
            hasWaited = true;
            pause = pause * 2 < LongestPause ? pause * 2 : LongestPause;
        }
    }

    /// <summary>Together with the result of the operation. Changes nothing when a job goes on with the lock.</summary>
    public static void AddFree(UnitOfWork work, SiteRuntime site, WorkLock held, Guid call)
    {
        work.Add(WorkPhase.Write, Free, [DbValue.Of(site.Environment.Name), DbValue.Bytes(held.Hash), DbValue.Of(call)]);
        // A job can wait for it.
        work.Ring(Hints.Job);
    }

    /// <summary>After a failure. It never throws: without an answer the lock ends with its time.</summary>
    public async Task FreeAsync(SiteRuntime site, WorkLock held, Guid call)
    {
        try
        {
            var work = units.Begin();
            AddFree(work, site, held, call);
            work.VerifyWith(static (_, _) => Task.FromResult(false));
            await work.CommitFinalAsync();
        }
        catch (Exception exception) when (exception is PortaqorException or CommitUnknownException)
        {
            // The database has logged it.
        }
    }
}
