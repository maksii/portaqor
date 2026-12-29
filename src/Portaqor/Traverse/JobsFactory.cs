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

        // One operation or step has to check its pending jobs together. Publish a start here only after its lock check passed.
        private readonly Lock _staging = new();
        private readonly Dictionary<(UnitOfWork Work, string Key), Pending> _single = [];
        private readonly HashSet<(UnitOfWork Work, string Hash)> _locks = [];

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
            var job = Definition(name, input, file);
            var decision = await modules.Access.DecideAsync(AccessRequest.ForStart(call, job, input), cancellationToken);
            if (!decision.IsAllowed) throw new PortaqorException(ErrorCode.Denied, $"{job.Label}: {decision.Reason}");
            var start = JobStart.For(call, job, input);
            if (decision.Row is { } row) start = start with { Record = new RowReference(row.Table, row.Id) };
            return await StoreAsync(start, file, cancellationToken);
        }

        private JobDefinition Definition(string name, object input, IncomingFile? file)
        {
            if (!modules.Registrations.Jobs.TryGetValue(name, out var job) || !job.Sites.Contains(call.Site))
            {
                throw new InvalidOperationException(modules.Registrations.DisabledJobs.ContainsKey(name)
                    ? $"The job '{name}' is switched off in Portaqor:Disabled." : $"There is no job '{name}' on the site {call.Site.Name}.");
            }

            if (job.File is null != file is null)
                throw new InvalidOperationException(job.File is null ? $"{job.Label} does not register AcceptsFile." : $"{job.Label} needs a file.");
            job.Input.Validate(input, call.Services);
            if (call.IsPublic && job.Public is null) throw new PortaqorException(ErrorCode.Denied, $"{job.Label} is not public.");
            return job;
        }

        private async Task<Guid> StoreAsync(JobStart start, IncomingFile? file, CancellationToken cancellationToken)
        {
            var job = start.Job!;
            var single = start.SingleKey is { } key ? $"{job.Name}/{Convert.ToHexStringLower(key)}" : null;
            StoredFile? stored = null;
            var counted = false;
            var saved = false;
            try
            {
                // A request stream can be opened only once, including when a competing start wins the commit.
                if (file is not null && single is not null && job.WhenRunning == WhenRunning.RefuseDifferentInput)
                    stored = await modules.Files.CopyAsync(call, job.File!, file, cancellationToken);
                if (single is not null && await FindExistingAsync(single, start, stored, cancellationToken) is { } existing) return existing;

                var unsaved = Interlocked.Increment(ref _unsaved);
                counted = true;
                await modules.Starter.CheckLimitAsync(call, unsaved - 1, cancellationToken);
                if (start.Lock is { } wanted) await modules.Locks.PrepareAsync(call, job, wanted, isInHandler: true, cancellationToken);
                if (file is not null) stored ??= await modules.Files.CopyAsync(call, job.File!, file, cancellationToken);
                var id = await SaveAsync(single, start with { FileId = stored?.Id }, stored, cancellationToken);
                saved = id == start.Id;
                return id;
            }
            catch (CommitUnknownException)
            {
                // Perhaps the job exists. Its file is then needed, and without a job it is deleted after an hour.
                stored = null;
                throw;
            }
            catch (PortaqorException exception) when (single is not null && exception.Code == ErrorCode.Limited)
            {
                if (await FindExistingAsync(single, start, stored, cancellationToken) is { } faster) return faster;
                throw;
            }
            finally
            {
                if (!saved) await DiscardAsync(stored, counted);
            }
        }

        private async Task DiscardAsync(StoredFile? file, bool counted)
        {
            if (counted) Interlocked.Decrement(ref _unsaved);
            if (file is not null) await modules.Files.DeleteAsync(file.Id, CancellationToken.None);
        }

        private async Task<Guid?> FindExistingAsync(string single, JobStart start, StoredFile? file, CancellationToken cancellationToken)
        {
            if (call.CurrentWork is { } current)
            {
                Pending? pending;
                lock (_staging) pending = _single.GetValueOrDefault((current, single));
                if (pending is not null) return pending.Reuse(start, file);
            }
            var existing = await modules.JobAccess.FindSingleAsync(call, start, file, MaxAge, cancellationToken);
            if (existing is { MayReuse: false }) throw Conflict(start);
            return existing?.Id;
        }

        private async Task<Guid> SaveAsync(string? single, JobStart start, StoredFile? file, CancellationToken cancellationToken)
        {
            while (true)
            {
                try
                {
                    var id = start.Id;
                    await call.SaveAsync("start of a job", work => id = Add(work, single, start, file), cancellationToken);
                    return id;
                }
                catch (PortaqorException exception) when (single is not null && DatabaseErrors.IsSecondJob(exception))
                {
                    // Only a start stored at once can lose here. Retry if the winner has already ended.
                    if (await FindExistingAsync(single, start, file, cancellationToken) is { } faster) return faster;
                }
            }
        }

        private Guid Add(UnitOfWork work, string? single, JobStart start, StoredFile? file)
        {
            if (call.CurrentWork == work && (single is not null || start is { Lock: not null, NeedsLockNow: true }))
            {
                var hash = start is { Lock: { } taken, NeedsLockNow: true } ? Convert.ToHexStringLower(taken.Hash) : null;
                lock (_staging)
                {
                    if (single is not null && _single.TryGetValue((work, single), out var known)) return known.Reuse(start, file);
                    if (hash is not null && !_locks.Add((work, hash))) throw ExclusiveLocks.IsBusy(start.Job!);
                    if (single is not null) _single.Add((work, single), Pending.For(start, file));
                }

                work.OnCommitted(() => Forget(work, single, hash));
            }

            modules.Starter.Add(work, start);
            if (file is not null) modules.Files.Attach(work, file.Id, start.Id);
            work.OnCommitted(() => Interlocked.Decrement(ref _unsaved));
            return start.Id;
        }

        private void Forget(UnitOfWork work, string? single, string? hash)
        {
            lock (_staging)
            {
                if (single is not null) _single.Remove((work, single));
                if (hash is not null) _locks.Remove((work, hash));
            }
        }

        private static PortaqorException Conflict(JobStart start) =>
            new(ErrorCode.Conflict, $"{start.Job!.Label} runs already for this key of OneAtATime.");

        private sealed record Pending(Guid Id, byte[]? Input, StoredFile? File)
        {
            public static Pending For(JobStart start, StoredFile? file) => start.Job!.WhenRunning == WhenRunning.RefuseDifferentInput
                ? new(start.Id, start.Input, file) : new(start.Id, null, null);

            public Guid Reuse(JobStart start, StoredFile? file)
            {
                if (start.Job!.WhenRunning == WhenRunning.Reuse) return Id;
                if (Input is null || !JobStart.SameInput(Input, start.Input)) throw Conflict(start);
                if (file is null && File is null) return Id;
                if (file is null || File is null || file.Name != File.Name || file.Size != File.Size || !file.Hash.AsSpan().SequenceEqual(File.Hash)) throw Conflict(start);
                return Id;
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
