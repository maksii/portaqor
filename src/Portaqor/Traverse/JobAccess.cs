using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;
using Portaqor.Threshold;

namespace Portaqor.Traverse;

internal sealed partial class JobAccess(
    IDatabase database, IAccessControl access, Registrations registrations, SiteRegistry sites, PortaqorSettings settings, SingleJobs singles, IInstance instance, ILogger<JobAccess> logger) : IJobAccess
{
    private readonly IDatabase _database = database;
    private readonly IAccessControl _access = access;
    private readonly ILogger _logger = logger;

    /// <summary>The start rule as the owner has to pass it now. A row is asked for Read as well, because its owner sees the result.</summary>
    private readonly FrozenDictionary<string, DataRules> _ownerRules = registrations.Jobs.ToFrozenDictionary(
        job => job.Key, job => OwnerRules(job.Value), StringComparer.Ordinal);

    public async Task<JobView> FindAsync(
        CallState call, Guid jobId, JobAction action, string? input, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        var jobs = await ReadAsync(call, action is JobAction.Watch ? StoredJob.ById : StoredJob.ForAccess, [jobId], cancellationToken);
        if (jobs.Count == 0) throw Denied(jobId, "it does not exist");
        var question = new Question(this, call, maxAge, cancellationToken);
        if (Find(call, jobs[0]) is not var (job, site, definition)) throw Denied(jobId, "it does not exist here");
        var rules = action switch
        {
            JobAction.Watch => definition.Watch,
            JobAction.Cancel => definition.Cancel,
            _ => definition.Inputs.GetValueOrDefault(input ?? "")?.Rules,
        };
        if (rules is null)
        {
            // Only somebody who may see the job learns that it has no such input.
            if (!await question.AllowsAsync(job, site, definition, definition.Watch)) throw Denied(jobId, definition.Watch.Label);
            throw PortaqorException.InvalidField("name", "This job has no such input.");
        }

        if (!await question.AllowsAsync(job, site, definition, rules)) throw Denied(jobId, rules.Label);
        // A caller can reach the API before readiness. Cancelling a queued or waiting job can end it immediately.
        if (action == JobAction.Cancel && !job.IsFinished && definition.HasEndWork) JobControl.RequireAnnouncement(instance);
        return View(job, site, rules) with { CanCancel = action is JobAction.Watch ? await question.MayCancelAsync(job, site, definition) : null };
    }

    public async Task<(Guid Id, bool MayReuse)?> FindSingleAsync(CallState call, JobStart start, Files.StoredFile? file, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        if (start.SingleKey is not { } key) return null;
        var definition = start.Job!;
        var isAdopted = false;
        while (true)
        {
            List<StoredJob?> found;
            using (call.Timings.Measure(CallPart.Database))
            {
                found = await _database.QueryAsync(
                    StoredJob.Single, [DbValue.Of(settings.Retention.VisitorJobKeys), DbValue.Of(call.Site.Environment.Name), DbValue.Of(call.Site.Name),
                        DbValue.Of(definition.Name), DbValue.Bytes(key)],
                    reader => reader.IsDBNull(0) ? null : StoredJob.Read(reader, registrations), cancellationToken);
            }

            if (found is []) return null;
            if (found[0] is not { } stored)
            {
                // Only jobs that nobody has looked at. One of them can have this key.
                if (isAdopted) return null;
                isAdopted = true;
                using (call.Timings.Measure(CallPart.Database)) await singles.AdoptAsync(definition, call.Site, cancellationToken);
                continue;
            }

            return (stored.Id, await MayReuseAsync(call, stored, start, file, maxAge, cancellationToken));
        }
    }

    private async Task<bool> MayReuseAsync(CallState call, StoredJob stored, JobStart start, Files.StoredFile? file, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        // No ID or match information leaves before the same checks as a read.
        if (Find(call, stored) is not var (job, site, known) || known.WhenRunning == WhenRunning.Refuse) return false;
        try
        {
            var question = new Question(this, call, maxAge, cancellationToken);
            if (!await question.AllowsAsync(job, site, known, known.Watch)) return false;
        }
        catch (PortaqorException exception) when (exception.Code is ErrorCode.Denied)
        {
            return false;
        }

        if (known.WhenRunning == WhenRunning.Reuse) return true;
        if (job.Version != start.Version) return false;
        using (call.Timings.Measure(CallPart.Database))
        {
            return await _database.QueryAsync(StoredJob.SameInput,
                [DbValue.Of(job.Id), DbValue.Json(start.Input), DbValue.Of(file?.Name), DbValue.Bytes(file?.Hash), DbValue.Of(file?.Size)],
                reader => reader.GetBoolean(0), cancellationToken) is [true];
        }
    }

    /// <summary>
    /// Refuses a visitor who does not hold the key of this job. No rule is asked: it only says whether anything of the request is worth reading,
    /// and <see cref="FindAsync"/> still decides.
    /// </summary>
    public async Task RequireKeyAsync(CallState call, Guid jobId, CancellationToken cancellationToken)
    {
        var jobs = await ReadAsync(call, StoredJob.ForAccess, [jobId], cancellationToken);
        if (jobs.Count == 0 || Find(call, jobs[0]) is not var (job, site, _) || !HoldsKey(call, job, site)) throw Denied(jobId, "no job has this key");
    }

    public async Task<IReadOnlyList<(ScopeAnswer Answer, SiteRuntime? Site)>> DecideManyAsync(
        CallState call, IReadOnlyList<Guid> jobIds, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        Dictionary<Guid, StoredJob> jobs;
        try
        {
            jobs = (await ReadAsync(call, StoredJob.ForAccess, jobIds, cancellationToken)).ToDictionary(job => job.Id);
        }
        catch (PortaqorException exception) when (exception.Code is ErrorCode.Unavailable)
        {
            return [.. jobIds.Select(_ => (ScopeAnswer.Unknown, (SiteRuntime?)null))];
        }

        var question = new Question(this, call, maxAge, cancellationToken);
        return await Task.WhenAll(jobIds.Select(async id =>
        {
            if (!jobs.TryGetValue(id, out var stored) || Find(call, stored) is not var (job, site, definition)) return (ScopeAnswer.Refused, (SiteRuntime?)null);
            var answer = await question.AnswerAsync(job, site, definition);
            return (answer, answer is ScopeAnswer.Refused ? null : site);
        }));
    }

    /// <summary>The own jobs of a contact on the site of the call that the contact may still see, newest first.</summary>
    public async Task<IReadOnlyList<JobView>> ListAsync(CallState call, JobFilter filter, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        if (call.Originator.ContactId is not { } contact) throw new PortaqorException(ErrorCode.Denied, "Only a contact has a list of jobs.");
        var question = new Question(this, call, maxAge, cancellationToken);
        var views = await Task.WhenAll((await ReadAsync(call, contact, filter, cancellationToken)).Select(async stored =>
            Find(call, stored) is var (job, site, definition) && await question.AllowsAsync(job, site, definition, definition.Watch)
                ? View(job, site, definition.Watch) with { CanCancel = await question.MayCancelAsync(job, site, definition) }
                : null));
        return [.. views.OfType<JobView>()];
    }

    private static bool HoldsKey(CallState call, StoredJob job, SiteRuntime site) =>
        site == call.Site && !job.KeyEnded && job.VisitorKeyHash is { } hash && call.Start.VisitorKeyHash is { } key && CryptographicOperations.FixedTimeEquals(hash, key);

    private static JobView View(StoredJob job, SiteRuntime site, DataRules rules) =>
        new(job.Id, job.Type, job.State, site, job.Originator, job.IsFinished, job.Wire) { Record = job.Record, Rule = rules.Rule.ToString(), IsTooLateToCancel = job.CancelState is "closed" };

    private static PortaqorException Denied(Guid jobId, string reason) => new(ErrorCode.Denied, $"Job {jobId} may not be used: {reason}.");

    private Task<List<StoredJob>> ReadAsync(CallState call, string sql, IReadOnlyList<Guid> ids, CancellationToken cancellationToken) =>
        ReadAsync(call, sql, [DbValue.Of(settings.Retention.VisitorJobKeys), DbValue.Of(ids), DbValue.Of(call.Site.Environment.Name)], cancellationToken);

    private Task<List<StoredJob>> ReadAsync(CallState call, Guid contact, JobFilter filter, CancellationToken cancellationToken) =>
        ReadAsync(call, StoredJob.OfContact,
            [
                DbValue.Of(settings.Retention.VisitorJobKeys), DbValue.Of(call.Site.Environment.Name), DbValue.Of(call.Site.Name), DbValue.Of(contact),
                DbValue.Of(filter.Type), DbValue.Of(filter.Record?.Table), DbValue.Of(filter.Record?.Id), DbValue.Of(filter.IsUnfinished),
            ],
            cancellationToken);

    private async Task<List<StoredJob>> ReadAsync(CallState call, string sql, Npgsql.NpgsqlParameter[] parameters, CancellationToken cancellationToken)
    {
        using (call.Timings.Measure(CallPart.Database)) return await _database.QueryAsync(sql, parameters, reader => StoredJob.Read(reader, registrations), cancellationToken);
    }

    /// <summary>Null when the job or its type does not exist for the site of the call. Work of Portaqor itself has no rules, so nobody finds it here.</summary>
    private (StoredJob Job, SiteRuntime Site, JobDefinition Definition)? Find(CallState call, StoredJob job) =>
        registrations.Jobs.TryGetValue(job.Type, out var definition)
        && definition.MatchesPublicStart(job.Originator.Kind, job.PublicStart)
        && definition.MatchesTarget(job.Record)
        && sites.Find(job.Site) is { } site && site.Environment == call.Site.Environment
        && definition.Sites.Contains(site)
        && (call.Sites.Contains(site) || definition.SharedWith.Contains(call.Site))
            ? (job, site, definition)
            : null;

    private static DataRules OwnerRules(JobDefinition job)
    {
        // A public rule runs only when the job starts: a code works once. The contact must still be active.
        if (job.Public is not null) return new DataRules { Label = $"{job.Label}, public", Rule = Rule.SignedIn(), Target = TargetKind.None };
        return job.Data.Target is TargetKind.Record or TargetKind.FoundRecord
            ? job.Data.For(job.Label, job.Data.Rule, job.Data.Required | Privilege.Read)
            : job.Data;
    }

    /// <summary>Whether the rules look at more of the input than the ID of the row, which is stored with the job.</summary>
    private static bool NeedInput(DataRules rules) =>
        rules.Rule.SelfAndParts().Any(part => part is CustomRule or IInputRule { Input: not null })
        || rules.Under is not null || rules.Lookups.Concat(rules.Links).Any(link => link.Id is not null);

    [LoggerMessage(Level = LogLevel.Error, Message = "It could not be decided who may see job {JobId}, so nobody may.")]
    private static partial void LogUndecided(ILogger logger, Exception exception, Guid jobId);

    /// <summary>One question about one or several jobs. The same part of it is asked once.</summary>
    private sealed class Question(JobAccess owner, CallState call, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        private ConcurrentDictionary<(string Label, SiteRuntime Site, Guid? Record, bool IsOwner, TimeSpan MaxAge), Lazy<Task<bool>>>? _answers;
        private ConcurrentDictionary<Guid, Lazy<Task<byte[]?>>>? _inputs;

        public async Task<ScopeAnswer> AnswerAsync(StoredJob job, SiteRuntime site, JobDefinition definition)
        {
            try
            {
                return await AllowsAsync(job, site, definition, definition.Watch) ? ScopeAnswer.Allowed : ScopeAnswer.Refused;
            }
            catch (PortaqorException exception) when (exception.Code is ErrorCode.Unavailable)
            {
                return ScopeAnswer.Unknown;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                LogUndecided(owner._logger, exception, job.Id);
                return ScopeAnswer.Refused;
            }
        }

        /// <summary>For a page that shows the button. The state of the job is worth more than this answer, so an outage only leaves it out.</summary>
        public async Task<bool?> MayCancelAsync(StoredJob job, SiteRuntime site, JobDefinition definition)
        {
            if (job.CancelState is not null) return false;
            try
            {
                return await AllowsAsync(job, site, definition, definition.Cancel);
            }
            catch (PortaqorException exception) when (exception.Code is ErrorCode.Unavailable)
            {
                return null;
            }
        }

        public async Task<bool> AllowsAsync(StoredJob job, SiteRuntime site, JobDefinition definition, DataRules rules)
        {
            // Without the key a visitor is nobody, whatever the rule says.
            if (call.IsPublic && !HoldsKey(call, job, site)) return false;
            var isOwner = rules.Rule.Contains<OwnerRule>() && await IsOwnerAsync(job, site, definition);
            if (isOwner && OwnerIsEnough(rules.Rule)) return true;
            // Roles and rows of another site say nothing about this job.
            if (!call.Sites.Contains(site) || rules.Rule is OwnerRule) return false;
            // Watching a job that reads a list or creates rows is no question about these rows.
            var asked = rules.Target is TargetKind.List or TargetKind.Create ? rules with { Target = TargetKind.None, Table = null, Named = Privilege.None } : rules;
            // An evaluator of the consumer sees the input of the job, as it sees the input of an operation.
            if (!asked.Rule.Contains<CustomRule>()) return await DecideAsync(asked, job, site, definition, isOwner, null);
            return await ReadInputAsync(job, definition) is { } input && await DecideAsync(asked, job, site, definition, isOwner, input);
        }

        private async Task<bool> IsOwnerAsync(StoredJob job, SiteRuntime site, JobDefinition definition)
        {
            if (call.IsPublic) return true;
            if (call.Originator.ContactId is not { } contact || job.Originator.ContactId != contact) return false;
            var rules = owner._ownerRules[definition.Name];
            if (!NeedInput(rules)) return await DecideAsync(rules, job, site, definition, false, null);
            return await ReadInputAsync(job, definition) is { } input && await DecideAsync(rules, job, site, definition, false, input);
        }

        private Task<bool> DecideAsync(DataRules rules, StoredJob job, SiteRuntime site, JobDefinition definition, bool isOwner, object? input)
        {
            // Nothing says which row it was.
            if (rules.Target is TargetKind.Record && job.Record is null) return Task.FromResult(false);
            var request = new AccessRequest
            {
                Call = call.ForSite(site),
                Rules = rules,
                RecordId = rules.Target is TargetKind.Record ? job.Record!.Value.Id : null,
                Input = input,
                IsOwner = isOwner,
                // Who asks does not know the job yet. It can want a fresher answer than its caller, as it does while it runs.
                MaxAge = definition.MaxDecisionAge < maxAge ? definition.MaxDecisionAge : maxAge,
            };
            if (input is not null) return AskAsync();
            var answers = LazyInitializer.EnsureInitialized(ref _answers);
            return answers.GetOrAdd((rules.Label, site, request.RecordId, isOwner, request.MaxAge), _ => new(AskAsync)).Value;

            async Task<bool> AskAsync() => (await owner._access.DecideAsync(request, cancellationToken)).AllowsJob();
        }

        /// <summary>Null when the input cannot be read any more. Then nobody can pass a rule that needs it.</summary>
        private async Task<object?> ReadInputAsync(StoredJob job, JobDefinition definition)
        {
            // Another instance, which is newer, can read it.
            if (job.Version > definition.Version) throw new PortaqorException(ErrorCode.Unavailable, $"Job {job.Id} has the newer version {job.Version}.");
            // Owner, watch and cancel can each need the same stored input. Share only this question's
            // database read. Every evaluator still receives a fresh object and makes its own decision.
            var inputs = LazyInitializer.EnsureInitialized(ref _inputs);
            var stored = inputs.GetOrAdd(job.Id, id => new(() => LoadInputAsync(id)));
            if (await stored.Value is not { } json) return null;
            try
            {
                return definition.ReadStored(job.Version, json, call.Services);
            }
            catch (Exception exception)
            {
                LogUndecided(owner._logger, exception, job.Id);
                return null;
            }
        }

        private async Task<byte[]?> LoadInputAsync(Guid id)
        {
            using var measured = call.Timings.Measure(CallPart.Database);
            var rows = await owner._database.QueryAsync("SELECT input FROM portaqor.job WHERE id = $1", [DbValue.Of(id)], reader => reader.Get<byte[]>(0), cancellationToken);
            return rows is [var input] ? input : null;
        }

        /// <summary>What the rule says when only its owner part is true.</summary>
        private static bool OwnerIsEnough(Rule rule) => rule switch
        {
            OwnerRule => true,
            AnyRule any => any.Parts.Any(OwnerIsEnough),
            AllRule all => all.Parts.All(OwnerIsEnough),
            _ => false,
        };
    }
}
