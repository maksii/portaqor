using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Files;
using Portaqor.Storage;
using Portaqor.Threshold;

namespace Portaqor.Traverse;

/// <summary>What <see cref="PortaqorContext.Jobs"/> needs, the same for every call.</summary>
internal sealed class JobsFactory(
    Registrations registrations, PortaqorSettings settings, IAccessControl access, IJobAccess jobAccess, IIncomingFiles files, JobStarter starter, EndedJobLog endedJobs) : IJobsFactory
{
    public IJobs Create(CallState call) => new Jobs(this, call);

    private sealed class Jobs(JobsFactory modules, CallState call) : IJobs
    {
        /// <summary>Jobs that the call is about to store. The database does not know them yet, and the limit counts them.</summary>
        private int _unsaved;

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
                throw new InvalidOperationException($"There is no job '{name}' on the site {call.Site.Name}.");
            if (job.File is null != file is null)
                throw new InvalidOperationException(job.File is null ? $"{job.Label} does not register AcceptsFile." : $"{job.Label} needs a file.");
            job.Input.Validate(input, call.Services);
            // Only a job that says so may work for somebody nobody knows.
            if (call.IsPublic && job.Public is null) throw new PortaqorException(ErrorCode.Denied, $"{job.Label} is not public.");
            var decision = await modules.Access.DecideAsync(AccessRequest.For(call, job, input), cancellationToken);
            if (!decision.IsAllowed) throw new PortaqorException(ErrorCode.Denied, $"{job.Label}: {decision.Reason}");

            var unsaved = Interlocked.Increment(ref _unsaved);
            StoredFile? stored = null;
            var isSaved = false;
            try
            {
                // Before the handler changes something in Dataverse: at the end the limit would undo the record of finished work.
                await modules.Starter.CheckLimitAsync(call, unsaved - 1, cancellationToken);
                if (file is not null) stored = await modules.Files.CopyAsync(call, job.File!, file, cancellationToken);
                var start = JobStart.For(call, job, input, stored?.Id);
                if (decision.Row is { } row) start = start with { Record = new RowReference(row.Table, row.Id) };
                await call.SaveAsync(
                    "start of a job",
                    work =>
                    {
                        modules.Starter.Add(work, start);
                        if (stored is not null) modules.Files.Attach(work, stored.Id, start.Id);
                        work.OnCommitted(() => Interlocked.Decrement(ref _unsaved));
                    },
                    cancellationToken);
                isSaved = true;
                return start.Id;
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
}
