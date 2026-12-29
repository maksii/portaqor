using System.Collections.Concurrent;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Files;
using Portaqor.Storage;
using Portaqor.Threshold;

namespace Portaqor.Traverse;

/// <summary>What <see cref="PortaqorContext.Jobs"/> needs, the same for every call.</summary>
internal sealed class JobsFactory(
    Registrations registrations, PortaqorSettings settings, IAccessControl access, IJobAccess jobAccess, IIncomingFiles files, JobStarter starter, EndedJobLog endedJobs, ExclusiveLocks locks) : IJobsFactory
{
    public IJobs Create(CallState call) => new Jobs(this, call);

    private sealed class Jobs(JobsFactory modules, CallState call) : IJobs
    {
        /// <summary>Jobs that the call is about to store. The database does not know them yet, and the limit counts them.</summary>
        private int _unsaved;

        /// <summary>
        /// The latest start for each key of <c>OneAtATime</c>, with the unit of work that will store it. Before its commit only this call knows it, and a
        /// second start in the same unit of work would make the whole commit fail.
        /// </summary>
        private readonly ConcurrentDictionary<string, (UnitOfWork Work, Guid Id)> _single = new(StringComparer.Ordinal);

        /// <summary>The locks that new jobs take with the unit of work that stores them.</summary>
        private readonly ConcurrentDictionary<(UnitOfWork Work, string Hash), Guid> _locks = new();

        private TimeSpan MaxAge => call.Definition?.MaxDecisionAge ?? modules.Settings.MaxDecisionAge;

        public Task<Guid> StartAsync<TInput>(string job, TInput input, CancellationToken cancellationToken) where TInput : class =>
            StartAsync(job, input, null, cancellationToken);

        Task<Guid> IJobs.StartAsync<TInput>(string job, TInput input, IncomingFile file, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(file);
            return StartAsync(job, input, file, cancellationToken);
        }

        public async Task SendInputAsync<TValue>(Guid jobId, string input, TValue value, CancellationToken cancellationToken) where TValue : class
        {
            ArgumentNullException.ThrowIfNull(value);
            call.Effects.ThrowIfReadOnly("input for a job");
            await call.Gate.PassAsync(cancellationToken);
            var job = await modules.JobAccess.FindAsync(call, jobId, JobAction.Input, input, MaxAge, cancellationToken);
            if (job.IsFinished) throw new PortaqorException(ErrorCode.Conflict, $"Job {jobId} has ended.");
            var contract = modules.Registrations.Jobs[job.Type].Inputs[input].Input;
            contract.Validate(value, call.Services);
            var json = contract.Write(value);
            await call.SaveAsync("input for a job", work => JobControl.AddInput(work, jobId, input, json, call.Originator), cancellationToken);
        }

        public async Task CancelAsync(Guid jobId, CancellationToken cancellationToken)
        {
            call.Effects.ThrowIfReadOnly("cancellation of a job");
            await call.Gate.PassAsync(cancellationToken);
            var job = await modules.JobAccess.FindAsync(call, jobId, JobAction.Cancel, null, MaxAge, cancellationToken);
            if (job.IsFinished) return;
            // Now, and not at the end of the handler, when its commit would fail.
            if (job.IsTooLateToCancel) throw new PortaqorException(ErrorCode.Conflict, $"Job {jobId} cannot be cancelled any more.") { Reason = JobControl.TooLate };
            var ended = new List<EndedJob>();
            await call.SaveAsync(
                "cancellation of a job",
                work =>
                {
                    JobControl.AddCancel(work, jobId, OriginatorText.WithoutPerson(call.Originator), ended);
                    // The unit of work can belong to the whole operation, so only its commit says when the job has ended.
                    work.OnCommitted(() => modules.EndedJobs.Write(ended));
                },
                cancellationToken);
        }

        private async Task<Guid> StartAsync(string name, object input, IncomingFile? file, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(input);
            call.Effects.ThrowIfReadOnly("start of a job");
            await call.Gate.PassAsync(cancellationToken);
            if (!modules.Registrations.Jobs.TryGetValue(name, out var job) || !job.Sites.Contains(call.Site))
            {
                throw new InvalidOperationException(modules.Registrations.DisabledJobs.ContainsKey(name)
                    ? $"The job '{name}' is switched off in Portaqor:Disabled." : $"There is no job '{name}' on the site {call.Site.Name}.");
            }

            if (job.File is null != file is null)
                throw new InvalidOperationException(job.File is null ? $"{job.Label} does not register AcceptsFile." : $"{job.Label} needs a file.");
            job.Input.Validate(input, call.Services);
            // Only a job that says so may work for somebody nobody knows.
            if (call.IsPublic && job.Public is null) throw new PortaqorException(ErrorCode.Denied, $"{job.Label} is not public.");
            var decision = await modules.Access.DecideAsync(AccessRequest.ForStart(call, job, input), cancellationToken);
            if (!decision.IsAllowed) throw new PortaqorException(ErrorCode.Denied, $"{job.Label}: {decision.Reason}");
            var single = job.SingleKeyOf(input) is { } key ? $"{job.Name}/{Convert.ToHexStringLower(key)}" : null;
            // Nobody else sees it before the commit. Asked before the limit, which counts it already.
            if (single is not null && call.CurrentWork is { } current && _single.TryGetValue(single, out var started) && started.Work == current) return started.Id;
            while (true)
            {
                if (await FindExistingAsync(job, input, cancellationToken) is { } existing) return existing;
                try
                {
                    return await StoreAsync(job, input, decision, file, cancellationToken);
                }
                catch (PortaqorException exception) when (DatabaseErrors.IsSecondJob(exception))
                {
                    // Only a start that is stored at once gets here. Another one was faster, and the next question finds it.
                }
                catch (PortaqorException exception) when (single is not null && exception.Code is ErrorCode.Limited)
                {
                    // The faster one can also be the last job that the limit allows.
                    if (await FindExistingAsync(job, input, cancellationToken) is { } faster) return faster;
                    throw;
                }
            }
        }

        /// <summary>The job that <c>OneAtATime</c> gives instead of a new one. A caller who may not watch it gets a conflict that does not name it.</summary>
        private async Task<Guid?> FindExistingAsync(JobDefinition job, object input, CancellationToken cancellationToken)
        {
            if (job.SingleKeyOf(input) is not { } key || await modules.JobAccess.FindSingleAsync(call, job, key, MaxAge, cancellationToken) is not { } existing) return null;
            return existing.MayWatch ? existing.Id
                : throw new PortaqorException(ErrorCode.Conflict, $"{job.Label} runs already for this key of OneAtATime, and the originator may not watch that job.");
        }

        private async Task<Guid> StoreAsync(JobDefinition job, object input, Decision decision, IncomingFile? file, CancellationToken cancellationToken)
        {
            var unsaved = Interlocked.Increment(ref _unsaved);
            StoredFile? stored = null;
            var isSaved = false;
            try
            {
                // Before the handler changes something in Dataverse: at the end the limit would undo the record of finished work.
                await modules.Starter.CheckLimitAsync(call, unsaved - 1, cancellationToken);
                if (job.LockOf(input) is { } wanted) await modules.Locks.PrepareAsync(call, job, wanted, isInHandler: true, cancellationToken);
                if (file is not null) stored = await modules.Files.CopyAsync(call, job.File!, file, cancellationToken);
                var start = JobStart.For(call, job, input, stored?.Id);
                if (decision.Row is { } row) start = start with { Record = new RowReference(row.Table, row.Id) };
                var id = start.Id;
                await call.SaveAsync(
                    "start of a job",
                    work =>
                    {
                        if (start.SingleKey is { } key)
                        {
                            var entry = _single.AddOrUpdate(
                                $"{job.Name}/{Convert.ToHexStringLower(key)}", (work, start.Id), (_, known) => known.Work == work ? known : (work, start.Id));
                            if (entry.Id != start.Id)
                            {
                                id = entry.Id;
                                return;
                            }
                        }

                        // Two jobs of one unit of work cannot both have the lock, and the commit would fail after everything else is done.
                        if (start is { Lock: { } taken, NeedsLockNow: true } && !_locks.TryAdd((work, Convert.ToHexStringLower(taken.Hash)), start.Id)) throw ExclusiveLocks.IsBusy(job);
                        modules.Starter.Add(work, start);
                        if (stored is not null) modules.Files.Attach(work, stored.Id, start.Id);
                        work.OnCommitted(() => Interlocked.Decrement(ref _unsaved));
                    },
                    cancellationToken);
                // Not when the same unit of work starts the job already: then its file is not needed.
                isSaved = id == start.Id;
                return id;
            }
            catch (CommitUnknownException)
            {
                // Perhaps the job exists. Its file is then needed, and without a job it is deleted after an hour.
                stored = null;
                throw;
            }
            finally
            {
                if (!isSaved)
                {
                    Interlocked.Decrement(ref _unsaved);
                    if (stored is not null) await modules.Files.DeleteAsync(stored.Id, CancellationToken.None);
                }
            }
        }
    }

    private Registrations Registrations { get; } = registrations;

    private PortaqorSettings Settings { get; } = settings;

    private IAccessControl Access { get; } = access;

    private IJobAccess JobAccess { get; } = jobAccess;

    private IIncomingFiles Files { get; } = files;

    private JobStarter Starter { get; } = starter;

    private EndedJobLog EndedJobs { get; } = endedJobs;

    private ExclusiveLocks Locks { get; } = locks;
}
