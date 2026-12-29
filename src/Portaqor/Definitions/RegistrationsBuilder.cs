using System.Collections.Frozen;
using System.Globalization;
using System.Text.RegularExpressions;
using Cronos;
using Portaqor.Configuration;
using Portaqor.Files;
using Portaqor.Rift;

namespace Portaqor.Definitions;

/// <summary>
/// Judges everything that was registered and makes the immutable definitions. It never stops at the first mistake: every problem
/// names its registration. What needs the metadata of Dataverse is checked later by the startup checks of Threshold.
/// </summary>
internal sealed partial class RegistrationsBuilder
{
    private const string NoteError = "LimitAuditNotes expects 0 to 20 notes and 8 to 500 characters per note.";
    private static readonly TimeSpan OneHour = TimeSpan.FromHours(1);

    private readonly PortaqorBuilder _registered;
    private readonly bool _contractOnly;
    private readonly PortaqorSettings _settings;
    private readonly SiteRegistry _sites;
    private readonly List<string> _problems;
    private readonly Dictionary<string, StampDefinition> _stamps = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, InputContract?> _inputs = [];
    private readonly Dictionary<Type, OutputContract?> _outputs = [];
    private readonly IServiceProvider _services;
    private readonly HashSet<string> _disabled;
    private readonly List<string> _disabledLabels = [];

    private RegistrationsBuilder(
        PortaqorBuilder registered, PortaqorSettings settings, SiteRegistry sites, IServiceProvider services, List<string> problems, bool contractOnly = false)
    {
        _contractOnly = contractOnly;
        _registered = registered;
        _settings = settings;
        _sites = sites;
        _services = services;
        _problems = problems;
        _disabled = settings.Disabled.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>With new problems the result is incomplete and must not be used.</summary>
    /// <remarks><c>services</c>: For consumer validation attributes in the input of a schedule.</remarks>
    public static Registrations Build(
        PortaqorBuilder registered, PortaqorSettings settings, SiteRegistry sites, IServiceProvider services, List<string> problems) =>
        new RegistrationsBuilder(registered, settings, sites, services, problems).Build();

    private Registrations Build()
    {
        HostSettings();
        var (operations, jobs, files, scopes, messages, states) = Browser();
        var services = Collect(_registered.OutsideServices, service => Service(service.Name, service.SignIn, service.Limits), service => service.Name, "service");
        Unregistered("Services", _settings.Services.Keys, _registered.OutsideServices.Select(service => service.Name));
        foreach (var name in _registered.Questions.Select(question => question.Service).Except(_registered.OutsideServices.Select(service => service.Name)))
            _problems.Add($"service {name}: Asks names a service that is not registered.");
        foreach (var name in _registered.ChangingPaths.Select(change => change.Service).Except(_registered.OutsideServices.Select(service => service.Name)))
            _problems.Add($"service {name}: Changes names a service that is not registered.");
        var callers = Collect(_registered.Callers, caller => Caller(caller, jobs), caller => caller.Name, "caller");
        Unregistered("Callers", _settings.Callers.Keys, _registered.Callers.Select(caller => caller.Name));
        var webhooks = Collect(_registered.Webhooks, webhook => Webhook(webhook.Type, webhook.Payload), webhook => webhook.Type, "webhook");
        Once(webhooks.Values, webhook => webhook.Content.Type, webhook => $"webhook {webhook.Type}");
        Endpoints();
        var schedules = Collect(_registered.Schedules, schedule => Schedule(schedule, jobs), schedule => schedule.Name, "schedule");
        var catchUps = Collect(_registered.CatchUps, catchUp => CatchUp(catchUp, schedules), catchUp => catchUp.Name, "catch-up");
        var information = Collect(_registered.InformationFields, field => Information(field.Name, field.MaxLength, field.Pattern, field.MayContainIds), field => field.Name, "additional information");
        AccessPaths();
        var contactCards = ContactCards();

        return new Registrations
        {
            Operations = Freeze(operations),
            Jobs = jobs.Where(job => !JobDisabled(job.Key)).ToFrozenDictionary(StringComparer.Ordinal),
            DisabledJobs = jobs.Where(job => JobDisabled(job.Key)).ToFrozenDictionary(StringComparer.Ordinal),
            Disabled = _disabledLabels,
            Scopes = Freeze(scopes),
            Messages = Freeze(messages),
            MessagesByType = messages.Values.GroupBy(message => message.Content.Type)
                .ToFrozenDictionary(group => group.Key, group => group.Count() == 1 ? group.Single() : null),
            States = Freeze(states),
            Callers = Freeze(callers),
            Services = Freeze(services),
            WebhooksByType = webhooks.Values.DistinctBy(webhook => webhook.Content.Type).ToFrozenDictionary(webhook => webhook.Content.Type),
            Schedules = Freeze(schedules),
            CatchUps = Freeze(catchUps),
            Files = Freeze(files),
            AccessPaths = _settings.AccessPaths.ToFrozenDictionary(StringComparer.Ordinal),
            Information = Freeze(information),
            Stamps = Freeze(_stamps),
            ContactCards = contactCards,
            HandlerNotes = _registered.Notes ?? AuditLimits.Default,
            GetDataverseToken = _registered.TokenSources.FirstOrDefault() ?? ((_, _) => throw new InvalidOperationException("DataverseToken was not called.")),
        };
    }

    private void HostSettings()
    {
        if (_registered.Notes is { Valid: false }) _problems.Add(NoteError);
        if (_registered.ResultLifetime is { } maximum && (maximum < TimeSpan.FromSeconds(1) || maximum > _settings.Retention.RequestKeys))
            _problems.Add("LimitResultRetention expects at least one second and no more than Retention:RequestKeys.");

        if (_registered.TokenSources.Count != 1) _problems.Add("DataverseToken must be called exactly once: it supplies the sign-in to Dataverse.");
        if (_registered.HasAdmin && _settings.Admin is null) _problems.Add("Portaqor:Admin is required, because the staff page was added with AddAdmin.");
        foreach (var stamp in _registered.Stamps) Stamp(stamp);
        foreach (var group in _registered.RetentionTasks.GroupBy(task => task.Name, StringComparer.Ordinal))
        {
            var label = $"retention task {group.Key}";
            Name(label, group.Key);
            if (group.Count() > 1) _problems.Add($"{label} is registered {group.Count()} times.");
            if (group.Any(task => task.Every < TimeSpan.FromMilliseconds(100) || task.Every > TimeSpan.FromDays(3650)))
                _problems.Add($"{label}: use an interval from 100 milliseconds to 3,650 days.");
        }
    }

    private (Dictionary<string, OperationDefinition> Operations, Dictionary<string, JobDefinition> Jobs, Dictionary<string, FilesDefinition> Files,
        Dictionary<string, ScopeDefinition> Scopes, Dictionary<string, MessageDefinition> Messages, Dictionary<string, StateDefinition> States) Browser()
    {
        var scopes = Collect(_registered.Scopes, Scope, scope => scope.Name, "scope");
        var operations = new Dictionary<string, OperationDefinition>(StringComparer.Ordinal);
        var jobs = new Dictionary<string, JobDefinition>(StringComparer.Ordinal);
        var files = new Dictionary<string, FilesDefinition>(StringComparer.Ordinal);
        foreach (var draft in _registered.Calls)
        {
            var before = _problems.Count;
            CallSettings(draft);
            switch (draft.Kind)
            {
                case DraftKind.Operation when Operation(draft) is { } operation && _problems.Count == before:
                    Add(operations, operation.Name, operation, operation.Label);
                    break;
                case DraftKind.Job when Job(draft, scopes) is { } job && _problems.Count == before:
                    Add(jobs, job.Name, job, job.Label);
                    break;
                case DraftKind.Files when Files(draft, operations, scopes) is { } notes && _problems.Count == before:
                    Add(files, notes.Name, notes, draft.Label);
                    break;
            }
        }

        foreach (var shown in jobs.Values.Where(job => !JobDisabled(job.Name)).SelectMany(job => job.ShownOn).GroupBy(shown => shown.Shown!.Scope)) shown.Key.ShownJobs = [.. shown];

        // Repeated names are also found among registrations that have other problems.
        foreach (var twice in _registered.Calls.GroupBy(draft => (draft.Kind, draft.Name)).Where(group => group.Count() > 1))
            _problems.Add($"{twice.First().Label} is registered {twice.Count()} times.");
        Disabled(operations, files);
        if (!_contractOnly && !_settings.Proxy.IsStated &&
            (operations.Values.Any(operation => operation.Public is not null) || jobs.Values.Any(job => job.Public is not null && !JobDisabled(job.Name))))
            _problems.Add("Portaqor:Proxy is required, because there are public operations or jobs: name the proxies in KnownNetworks or KnownProxies, or set None to true.");

        var messages = Collect(_registered.Messages, message => Message(message, scopes), message => message.Name, "message");
        var states = Collect(_registered.States, state => State(state, scopes), state => state.Name, "state");
        return (operations, jobs, files, scopes, messages, states);
    }

    private void CallSettings(CallDraft draft)
    {
        Name(draft.Label, draft.Name);
        Report(draft.Label, draft.Problems);
        if (draft.NoteLimits is { Valid: false }) _problems.Add($"{draft.Label}: {NoteError}");
        if (draft.ResultLifetime is { } lifetime && (lifetime < TimeSpan.FromSeconds(1) || (!_contractOnly && lifetime > _settings.Retention.RequestKeys)))
            _problems.Add($"{draft.Label}: KeepResultFor expects at least one second and no more than Retention:RequestKeys.");
    }

    private bool JobDisabled(string name) => _disabled.Count > 0 && (_disabled.Contains(name) || _disabled.Contains($"job {name}"));

    /// <summary>
    /// Takes out what is switched off, after all of it was judged: nobody should find its mistakes only when they switch it on. The jobs stay until the
    /// schedules and events that start them are judged as well.
    /// </summary>
    private void Disabled(Dictionary<string, OperationDefinition> operations, Dictionary<string, FilesDefinition> files)
    {
        if (_disabled.Count == 0) return;
        var known = _registered.Calls.Select(draft => draft.Name).Concat(_registered.Calls.Select(draft => draft.Label))
            .Concat(operations.Keys).Concat(operations.Values.Select(operation => operation.Label)).ToHashSet(StringComparer.Ordinal);
        foreach (var name in _disabled.Where(name => !known.Contains(name)).Order(StringComparer.Ordinal))
            _problems.Add($"Portaqor:Disabled names '{name}', which is not a registered operation, job or files registration.");
        _disabledLabels.AddRange(_registered.Calls.Where(draft => _disabled.Contains(draft.Name) || _disabled.Contains(draft.Label))
            .Select(draft => draft.Label).Order(StringComparer.Ordinal));
        foreach (var name in files.Keys.Where(name => _disabled.Contains(name) || _disabled.Contains($"files {name}")).ToArray())
        {
            var made = files[name];
            files.Remove(name);
            foreach (var action in made.Notes.Keys) operations.Remove(FileOperationDefinitions.NameOf(made, action));
        }

        foreach (var operation in operations.Values.Where(operation => _disabled.Contains(operation.Name) || _disabled.Contains(operation.Label)).ToArray())
        {
            operations.Remove(operation.Name);
            if (!_disabledLabels.Contains(operation.Label)) _disabledLabels.Add(operation.Label);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------------
    // Operations, jobs, files
    // ---------------------------------------------------------------------------------------------------------------------

    private OperationDefinition? Operation(CallDraft draft)
    {
        if (!Common(draft, out var parts)) return null;
        var label = draft.Label;
        if (draft.SharesRecordCheck) CheckSharing(draft);
        if (draft.ReadOnly && (draft.Writes.Count + draft.Lookups.Count + draft.Links.Count > 0
            || (draft.Privilege & (Privilege.Create | Privilege.Write | Privilege.Delete)) != 0))
            _problems.Add($"{label}: ReadOnly does not fit columns, links or privileges that change something. To ask only whether the caller has such a privilege, name it in RequiresAlso.");
        if (draft.ResultLifetime is not null && parts.Result.Type == typeof(None))
            _problems.Add($"{label}: KeepResultFor requires an operation with a result.");
        if (draft.ReadOnly && draft.DiscardsResult is not null) _problems.Add($"{label}: the result of a ReadOnly operation is never stored. Remove DiscardResult or KeepResult.");
        if (draft.ExpectsVersion is not null && draft.Target is not TargetKind.Record) _problems.Add($"{label}: ExpectsVersion needs OnRecord with the field that holds the ID.");
        if (draft.PublicLimits is not null && draft.TimeLimit is not null) _problems.Add($"{label}: a public operation takes its time limit from PublicLimits. Remove TimeLimit.");
        return new OperationDefinition
        {
            Name = draft.Name,
            Sites = parts.Sites,
            Data = parts.Data,
            RecordId = draft.RecordId,
            MaxDecisionAge = draft.MaxDecisionAge ?? _settings.MaxDecisionAge,
            BodyLimit = parts.BodyLimit,
            PerMinute = draft.PerMinute ?? _settings.Limits.PerMinute,
            TimeLimit = draft.PublicLimits is { } limits ? TimeSpan.FromSeconds(limits.Seconds) : draft.TimeLimit ?? _settings.Limits.Duration,
            AuditRequired = draft.AuditRequired,
            Notes = (draft.Owner.Notes ?? AuditLimits.Default).Tighten(draft.NoteLimits),
            FailureDisclosure = draft.FailureDisclosure,
            Public = parts.Public,
            File = parts.File,
            Logs = draft.Logs,
            Input = parts.Input,
            Result = parts.Result,
            Handler = draft.Handler!,
            Exclusive = draft.Exclusive,
            ReadOnly = draft.ReadOnly,
            SharesRecordCheck = draft.SharesRecordCheck,
            ResultLifetime = parts.Result.Type == typeof(None) ? null : draft.ReplayFor,
            DiscardsResult = Discards(draft, parts.Result.Type),
            ExpectsVersion = draft.ExpectsVersion,
        };
    }

    private void CheckSharing(CallDraft draft)
    {
        var label = $"{draft.Label}: SharesRecordCheck";
        if (draft.Target is not TargetKind.Record || draft.RecordId is null) _problems.Add($"{label} needs OnRecord with the field that holds the ID.");
        if (draft.ExpectsVersion is not null) _problems.Add($"{label} cannot use ExpectsVersion because a shared check has no current version.");
        if (draft.Reads.Count + draft.ReadsFrom.Count > 0) _problems.Add($"{label} exposes the ID only. Remove Reads and ReadsFrom or use a fresh record check.");
        if (draft.Writes.Count + draft.Lookups.Count + draft.Links.Count + draft.ChangesAccess.Count > 0 || draft.DeletesChildRows)
            _problems.Add($"{label} forbids Dataverse changes. Remove Writes, Lookup, Links, ChangesAccess and DeletesChildRows or use a fresh record check.");
    }

    private bool Discards(CallDraft draft, Type result) => draft.DiscardsResult ?? (_registered.DiscardsResults && result != typeof(None));

    private JobDefinition? Job(CallDraft draft, Dictionary<string, ScopeDefinition> scopes)
    {
        if (!Common(draft, out var parts)) return null;
        var label = draft.Label;
        JobOptions(draft, parts);
        var inputs = JobInputs(draft, parts);

        if (draft.Start is { } start)
        {
            RuleFits($"{label}, AllowStart", start, parts.Data.Target, draft.Table, input: draft.InputType, isExtra: true);
            if (draft.PublicLimits is not null && KnowsContact(start)) _problems.Add($"{label}, AllowStart: {PublicRules}");
        }

        if (draft.Progress == typeof(OutgoingFile)) _problems.Add($"{label}: progress data must be JSON. A file cannot be sent with a progress report.");
        JobRule($"{label}, Watch", draft.Watch, draft);
        JobRule($"{label}, Cancel", draft.Cancel, draft);
        if (draft.LiveProgressBytes is < 0 or > 1024) _problems.Add($"{label}: LiveProgressData must be from 0 to 1024 bytes.");
        return new JobDefinition
        {
            Name = draft.Name,
            Sites = parts.Sites,
            Data = parts.Data,
            RecordId = draft.RecordId,
            MaxDecisionAge = draft.MaxDecisionAge ?? _settings.MaxDecisionAge,
            BodyLimit = parts.BodyLimit,
            PerMinute = draft.PerMinute ?? _settings.Limits.PerMinute,
            TimeLimit = draft.TimeLimit ?? OneHour,
            AuditRequired = draft.AuditRequired,
            Notes = (draft.Owner.Notes ?? AuditLimits.Default).Tighten(draft.NoteLimits),
            FailureDisclosure = draft.FailureDisclosure,
            Public = parts.Public,
            File = parts.File,
            Logs = draft.Logs,
            Input = parts.Input,
            Result = parts.Result,
            Handler = draft.Handler!,
            Exclusive = draft.Exclusive,
            Version = draft.Version,
            Converters = draft.Converters.DistinctBy(converter => converter.Version).ToFrozenDictionary(converter => converter.Version, converter => converter.Convert),
            StartableByPages = draft.StartableByPages,
            Progress = draft.Progress is { } progress ? Output($"{label}, Progress", progress) : null,
            Start = draft.Start is { } extra ? parts.Data with { Rule = Rule.All(parts.Data.Rule, extra) } : parts.Data,
            Resubmittable = draft.Resubmittable,
            Watch = parts.Data.For($"{label}, Watch", draft.Watch ?? Rule.Owner(), parts.Data.Table is null ? Privilege.None : Privilege.Read | parts.Data.Also),
            Cancel = parts.Data.For($"{label}, Cancel", draft.Cancel ?? Rule.Owner(), parts.Data.Named | parts.Data.Also),
            Inputs = Freeze(inputs),
            MaxFailures = draft.Attempts ?? 5,
            AtMost = draft.AtMost,
            SingleKey = draft.SingleKey,
            WhenRunning = draft.WhenRunning,
            Discards = DataAge(label, draft),
            UnlockedWaits = draft.UnlockedWaits,
            UnlockBeforeEnd = draft.UnlockBeforeEnd,
            OnEnded = draft.OnEnded,
            Notice = draft.Notice,
            EndOutcomes = draft.EndOutcomes,
            Retry = draft.Retry,
            Outage = draft.Outage ?? OutageSchedule.Default,
            EndRetry = draft.EndRetry,
            EndAttempts = draft.EndAttempts,
            EndTimeLimit = draft.EndTimeLimit ?? TimeSpan.FromMinutes(10),
            EndAtMost = draft.EndAtMost,
            LiveProgressBytes = draft.LiveProgressBytes,
            ShownOn = [.. draft.ShownOn.Select(shown => Shown(draft, parts.Sites, shown.Scope, shown.Rule, shown.IncludeStarter, shown.ListLimit, scopes)).OfType<ScopeDefinition>()],
            SharedWith = OtherSites(label, draft.SharedWith, parts.Sites),
        };
    }

    private void JobOptions(CallDraft draft, Parts parts)
    {
        var label = draft.Label;
        if (draft.ResultType == typeof(OutgoingFile)) _problems.Add($"{label}: a job cannot return a file. Write it to a note, or offer an operation that returns it.");
        if (draft.ExpectsVersion is not null) _problems.Add($"{label}: ExpectsVersion is only for operations, because a job runs later.");
        if (draft.PublicLimits is not null && !draft.StartableByPages) _problems.Add($"{label}: Public needs StartableByPages.");
        if (!_contractOnly && parts.File is { } file && file.MaxBytes > _settings.Files.MaxMb * 1024L * 1024L) _problems.Add($"{label}: AcceptsFile allows more than Portaqor:Files:MaxMb ({_settings.Files.MaxMb} MB).");
        if (draft.Resubmittable && (parts.File is not null || draft.PublicLimits is not null))
            _problems.Add($"{label}: Resubmittable cannot be used with AcceptsFile or Public.");
        if (draft.Version < 1) _problems.Add($"{label}: the version must be 1 or more.");
        JobAttempts(draft);
        var versions = draft.Converters.Select(converter => converter.Version).ToList();
        if (versions.Distinct().Count() != versions.Count || versions.Any(version => version < 1 || version >= draft.Version)
            || (versions.Count > 0 && versions.Min() != draft.Version - versions.Count))
            _problems.Add($"{label}: FromVersion must cover each older version once, without a gap up to version {draft.Version - 1}.");
    }

    private void JobAttempts(CallDraft draft)
    {
        var label = draft.Label;
        if (draft.Attempts < 1) _problems.Add($"{label}: Attempts must be 1 or more.");
        if (draft.OnEnded is null && draft.Notice is null && (draft.EndRetry is not null || draft.EndTimeLimit is not null || draft.EndAttempts is not null))
            _problems.Add($"{label}: EndRetryDelays, EndLimits and EndAttempts require OnEnded or NotifyStarter.");
        if (draft.EndAttempts < 1) _problems.Add($"{label}: EndAttempts must be 1 or more.");
        if (draft.EndTimeLimit is { } endLimit && (endLimit <= TimeSpan.Zero || endLimit > TimeSpan.FromDays(1) || draft.EndAtMost < 1))
            _problems.Add($"{label}: EndLimits needs a positive time of at most one day and a positive limit per site when supplied.");
        if (draft.AtMost < 1) _problems.Add($"{label}: AtMost must be 1 or more.");
    }

    private Dictionary<string, JobInputDefinition> JobInputs(CallDraft draft, Parts parts)
    {
        var label = draft.Label;
        var inputs = new Dictionary<string, JobInputDefinition>(StringComparer.Ordinal);
        foreach (var (name, type, rule) in draft.Inputs)
        {
            var inputLabel = $"{label}, input {name}";
            Name(inputLabel, name);
            JobRule(inputLabel, rule, draft);
            if (Input(inputLabel, type) is { } contract)
                Add(inputs, name, new JobInputDefinition(name, contract, parts.Data.For(inputLabel, rule ?? Rule.Owner(), parts.Data.Named | parts.Data.Also)), inputLabel);
        }

        if (draft.UnlockedWaits is { } names && (draft.Exclusive is null || inputs.Count == 0 || names.Any(name => name is null || !inputs.ContainsKey(name))))
            _problems.Add($"{label}: ReleaseLockWhileWaiting needs Exclusive and registered inputs.");
        if (draft.UnlockBeforeEnd && (draft.Exclusive is null || draft.OnEnded is null))
            _problems.Add($"{label}: ReleaseLockBeforeEndHandler needs Exclusive and OnEnded.");
        return inputs;
    }

    /// <summary>The scope once more with the rule of the job, so that a page is asked about it as about any other scope.</summary>
    private ScopeDefinition? Shown(CallDraft draft, FrozenSet<SiteRuntime> sites, string name, Rule rule, bool? includeStarter, int listLimit, Dictionary<string, ScopeDefinition> scopes)
    {
        var label = $"{draft.Label}, ShownOn {name}";
        if (draft.ShownOn.Count(shown => shown.Scope == name) > 1)
        {
            // Once is enough.
            if (!_problems.Contains($"{label}: is called twice for this scope.")) _problems.Add($"{label}: is called twice for this scope.");
            return null;
        }

        if (!scopes.TryGetValue(name, out var scope))
        {
            _problems.Add($"{label}: there is no such scope, or it has a problem of its own.");
            return null;
        }

        if (listLimit is < 1 or > 50) _problems.Add($"{label}: listLimit must be from 1 to 50.");
        if (includeStarter is true && scope.Presence != PresenceMode.Viewers) _problems.Add($"{label}: includeStarter needs TrackPresence with contact IDs.");
        if (draft.Target is not (TargetKind.Record or TargetKind.FoundRecord)) _problems.Add($"{label}: the job is about no record. Use OnRecord.");
        else if (scope.Data.Table != draft.Table) _problems.Add($"{label}: the job is about a row of '{draft.Table}', and the scope {(scope.Data.Table is null ? "has no table" : $"about one of '{scope.Data.Table}'")}.");
        if (!sites.Any(scope.IsOn)) _problems.Add($"{label}: the scope is on none of the sites of the job.");
        RuleFits(label, rule, TargetKind.Record, scope.Data.Table);
        return new ScopeDefinition
        {
            Name = scope.Name,
            Data = new DataRules { Label = label, Rule = rule, Target = scope.Data.Target, Table = scope.Data.Table, Named = scope.Data.Named, MaxRecordAge = scope.Data.RecordAge(RecordAge(draft.MaxRecordAge)) },
            Sites = scope.Sites,
            SharedWith = scope.SharedWith,
            Shown = new JobShown(draft.Name, scope) { IncludeStarter = includeStarter, ListLimit = listLimit },
            MaxDecisionAge = draft.MaxDecisionAge ?? _settings.MaxDecisionAge,
        };
    }

    /// <summary>Ten minutes, because a page that comes back within them still gets the events it missed and then reads the result.</summary>
    private JobDataAge? DataAge(string label, CallDraft draft)
    {
        if (!(draft.DiscardsResult ?? _registered.DiscardsResults)) return null;
        var after = draft.DataAge.After ?? TimeSpan.FromMinutes(10);
        var afterFailure = draft.DataAge.AfterFailure ?? (after > TimeSpan.FromDays(1) ? after : TimeSpan.FromDays(1));
        if (after < TimeSpan.FromMinutes(1)) _problems.Add($"{label}: DiscardData must leave at least one minute, so that the page can read the result.");
        if (afterFailure < after) _problems.Add($"{label}: DiscardData must keep the data of a failed job at least as long as that of the others.");
        return new JobDataAge(after, afterFailure);
    }

    /// <summary>Watching, cancelling and answering. A row rule needs the row of the job.</summary>
    private void JobRule(string label, Rule? rule, CallDraft draft)
    {
        if (rule is null) return;
        if (draft.Target is TargetKind.List or TargetKind.Create && (rule.Contains<BaselineRule>() || rule.Contains<PathRule>()))
            _problems.Add($"{label}: Baseline and Path need one record, and this job has none. Use Owner, Roles, SignedIn, Systems, Callers or Custom.");
        else RuleFits(label, rule, draft.Target ?? TargetKind.None, draft.Table, ownerAllowed: true);
    }

    private FilesDefinition? Files(CallDraft draft, Dictionary<string, OperationDefinition> operations, Dictionary<string, ScopeDefinition> scopes)
    {
        var label = draft.Label;
        var table = Table(label, draft.Table, "table");
        var sites = Sites(label, draft.Sites);
        RuleRequired(label, "Allow", draft.Rule);
        RuleRequired(label, "Notes", draft.Notes);
        if (draft.Rule is { } rule) RuleFits(label, rule, TargetKind.Record, draft.Table);
        Also(label, draft.Also, TargetKind.Record, draft.Rule);
        if (draft.Actions is FileActions.None) _problems.Add($"{label}: Can is required: name the actions that exist.");
        if (draft.ChangeScope is { } name) FileScope(label, name, table, sites, scopes);
        var file = File(label, "Accepts", draft);
        if ((draft.Actions & (FileActions.Upload | FileActions.Replace)) != 0 && draft.File is null) _problems.Add($"{label}: Accepts is required for upload and replace.");
        Limits(label, draft);
        var byPortal = draft.Notes is BaselineRule;
        if (draft.Notes is { } notes)
        {
            if (!byPortal && notes.Contains<BaselineRule>()) _problems.Add($"{label}: Notes takes Rule.Baseline() alone, or a rule without it. The portal's permissions are about notes, every other rule is about the record.");
            else if (!byPortal) RuleFits($"{label}, Notes", notes, TargetKind.Record, draft.Table);
        }

        if (table is null || draft.Rule is null || draft.Notes is null) return null;
        var actions = Enum.GetValues<FileActions>().Where(action => action is not (FileActions.None or FileActions.All) && draft.Actions.HasFlag(action)).ToList();
        var age = RecordAge(draft.MaxRecordAge);
        var definition = new FilesDefinition
        {
            Name = draft.Name,
            Table = table,
            NotesByPortal = byPortal,
            Notes = actions.ToFrozenDictionary(action => action, action => NoteRules($"{label}, Notes", action, draft.Notes, table, byPortal, age)),
            File = file,
        };
        foreach (var action in actions)
        {
            var operation = FileOperationDefinitions.Create(definition, action, draft, sites, _settings, result => Discards(draft, result));
            Name(operation.Label, operation.Name);
            Add(operations, operation.Name, operation, operation.Label);
        }

        return definition;
    }

    private void FileScope(string label, string name, string? table, FrozenSet<SiteRuntime> sites, Dictionary<string, ScopeDefinition> scopes)
    {
        if (!scopes.TryGetValue(name, out var scope)) _problems.Add($"{label}: the scope '{name}' is not registered, or has a problem of its own.");
        else if (scope.Data.Table != table) _problems.Add($"{label}: AnnounceChanges needs a scope on records of '{table}'.");
        else
        {
            foreach (var site in sites.Where(site => !scope.IsOn(site)))
                _problems.Add($"{label}: the scope '{name}' does not exist on the site '{site.Name}'.");
        }
    }

    private static DataRules NoteRules(string label, FileActions action, Rule rule, string table, bool byPortal, TimeSpan age)
    {
        var reads = action is FileActions.List or FileActions.Download;
        if (!byPortal) return new DataRules
        {
            Label = label, Rule = rule, Target = TargetKind.Record, Table = table, Named = reads ? Privilege.Read : Privilege.Write, MaxRecordAge = age,
        };
        return new DataRules
        {
            Label = label,
            Rule = rule,
            MaxRecordAge = age,
            Target = action switch { FileActions.List => TargetKind.List, FileActions.Upload => TargetKind.Create, _ => TargetKind.Record },
            Table = DataRules.Notes,
            Reads = action is FileActions.Upload ? [] : NoteColumns.Reads,
            Writes = action is FileActions.Upload or FileActions.Replace ? NoteColumns.Writes : [],
            Under = action is FileActions.Upload ? new UnderRule("objectid", table, input => ((FileUploadInput)input).RecordId) : null,
            Named = action switch
            {
                FileActions.Upload => Privilege.Create,
                FileActions.Replace => Privilege.Read | Privilege.Write,
                FileActions.Delete => Privilege.Read | Privilege.Delete,
                _ => Privilege.Read,
            },
        };
    }

    private sealed record Parts(
        FrozenSet<SiteRuntime> Sites, DataRules Data, int BodyLimit, PublicRule? Public, FileRule? File, InputContract Input, OutputContract Result);

    private bool Common(CallDraft draft, out Parts parts)
    {
        var label = draft.Label;
        var sites = Sites(label, draft.Sites);
        var target = draft.Target ?? TargetKind.None;
        Target(draft, target);
        Also(label, draft.Also, target, draft.Rule);
        Columns(draft, target);
        var publicRule = Public(draft);
        var file = File(label, "AcceptsFile", draft);
        Limits(label, draft);
        if (draft.Exclusive is { } exclusive)
        {
            Name($"{label}, Exclusive", exclusive.Name);
            if (!Enum.IsDefined(exclusive.WhenBusy)) _problems.Add($"{label}: Exclusive has an unknown value for whenBusy.");
            if (draft.ReadOnly) _problems.Add($"{label}: a ReadOnly operation changes nothing and needs no Exclusive. Remove one of them.");
        }

        var input = Input(label, draft.InputType);
        var result = Output(label, draft.ResultType);
        parts = null!;
        if (draft.Rule is null || draft.Handler is null || input is null || result is null) return false;
        parts = new Parts(
            sites,
            new DataRules
            {
                Label = label,
                Rule = draft.Rule,
                MaxRecordAge = RecordAge(draft.MaxRecordAge),
                Target = target,
                Table = draft.Table,
                Reason = draft.Reason,
                Named = draft.Privilege,
                Also = draft.Also ?? Privilege.None,
                Reads = Set(draft.Reads),
                ReadsFrom = draft.ReadsFrom.Where(entry => entry.Table is not null).GroupBy(entry => entry.Table)
                    .ToFrozenDictionary(group => group.Key, group => Set(group.Select(entry => entry.Column)), StringComparer.Ordinal),
                Writes = Set(draft.Writes),
                Lookups = [.. draft.Lookups.Select(link => new LinkRule(link.Name, link.Table, link.Id, link.Rule ?? draft.Rule))],
                Links = [.. draft.Links.Select(link => new LinkRule(link.Name, link.Table, link.Id, link.Rule ?? draft.Rule))],
                ChangesAccess = Set(draft.ChangesAccess),
                DeletesChildRows = draft.DeletesChildRows,
                Under = draft.Under,
            },
            (draft.PublicLimits?.BodyKb ?? draft.BodyKb ?? _settings.Limits.BodyKb) * 1024,
            publicRule,
            file,
            input,
            result);
        return true;
    }

    private void Target(CallDraft draft, TargetKind target)
    {
        var label = draft.Label;
        if (draft.Target is null) _problems.Add($"{label}: say what it is about with OnRecord, OnList, OnCreate or WithoutRecord.");
        if (draft.Handler is null) _problems.Add($"{label}: Handle is required.");
        RuleRequired(label, "Allow", draft.Rule);
        if (draft.Target is TargetKind.None && string.IsNullOrWhiteSpace(draft.Reason)) _problems.Add($"{label}: WithoutRecord needs a reason.");
        if (target is not TargetKind.None) Table(label, draft.Table, "table");
        if (draft.Rule is { } rule)
        {
            RuleFits(label, rule, target, draft.Table, input: draft.InputType);
            if (draft.PublicLimits is not null && KnowsContact(rule)) _problems.Add($"{label}: {PublicRules}");
            if (draft.PublicLimits is not null && !rule.Contains<CustomRule>()) _problems.Add($"{label}: a public registration needs a Custom rule.");
        }
    }

    /// <summary>The privileges of <c>RequiresAlso</c> are asked about a row that exists.</summary>
    private void Also(string label, Privilege? also, TargetKind target, Rule? rule)
    {
        if (also is not { } privileges) return;
        if (target is not (TargetKind.Record or TargetKind.FoundRecord or TargetKind.List)) _problems.Add($"{label}: RequiresAlso needs OnRecord or OnList, because it asks about rows that exist.");
        if (privileges is Privilege.None) _problems.Add($"{label}: RequiresAlso needs a privilege.");
        if ((privileges & ~DataRules.KnownPrivileges) != 0) _problems.Add($"{label}: RequiresAlso names an unknown privilege.");
        if (privileges.HasFlag(Privilege.Create)) _problems.Add($"{label}: RequiresAlso is about existing rows, and Create is about new ones.");
        if (rule is not null && !rule.AsksForPrivileges) _problems.Add($"{label}: RequiresAlso needs a rule that asks for privileges: Baseline, Path or Custom. {rule} would let everybody pass who may read.");
    }

    private static FrozenSet<string> Set(IEnumerable<string> names) => names.Where(name => name is not null).ToFrozenSet(StringComparer.Ordinal);

    private void Columns(CallDraft draft, TargetKind target)
    {
        var label = draft.Label;
        if (target is TargetKind.None)
        {
            if (draft.Reads.Count + draft.ReadsFrom.Count + draft.Writes.Count + draft.Lookups.Count + draft.Links.Count + draft.ChangesAccess.Count > 0
                || draft.DeletesChildRows || draft.Under is not null)
                _problems.Add($"{label}: columns, lookups and links need a table. WithoutRecord has none.");
            return;
        }

        RecordPrivileges(draft, target);
        ColumnNames(draft);
        ChangedColumns(draft);
        LinkRules(draft);
        ReservedColumns(draft);
    }

    private void RecordPrivileges(CallDraft draft, TargetKind target)
    {
        var label = draft.Label;
        if (target is TargetKind.Record or TargetKind.FoundRecord)
        {
            if (draft.Privilege is Privilege.None) _problems.Add($"{label}: OnRecord needs a privilege.");
            if ((draft.Privilege & ~DataRules.KnownPrivileges) != 0) _problems.Add($"{label}: OnRecord names an unknown privilege.");
            if (draft.Privilege.HasFlag(Privilege.Create)) _problems.Add($"{label}: OnRecord is about an existing row. Use OnCreate for new ones.");
        }

        if (target is TargetKind.FoundRecord && draft.Rule?.Contains<CustomRule>() == false) _problems.Add($"{label}: OnRecord without an ID field needs a Custom rule that finds the row.");
    }

    private void ColumnNames(CallDraft draft)
    {
        var label = draft.Label;
        var table = draft.Table;
        foreach (var column in draft.Reads.Concat(draft.Writes).Concat(draft.Rule?.SelfAndParts().OfType<CustomRule>().SelectMany(custom => custom.DecidesBy) ?? [])) Column(label, table, column);
        foreach (var (joined, column) in draft.ReadsFrom)
        {
            if (Table(label, joined, "joined table", isJoined: true) is null) continue;
            Column(label, joined, column);
            if (ProtectedNames.IsStaffTable(joined) && !ProtectedNames.IsStaffName(joined, column)) _problems.Add($"{label}: only the name of '{joined}' can be read.");
        }
    }

    private void ChangedColumns(CallDraft draft)
    {
        var label = draft.Label;
        var changes = draft.Privilege & (Privilege.Write | Privilege.Create);
        if (draft.Writes.Count + draft.Lookups.Count > 0 && changes == Privilege.None) _problems.Add($"{label}: Writes and Lookup need Privilege.Write or OnCreate.");
        if (draft.Links.Count > 0 && !draft.Privilege.HasFlag(Privilege.Write)) _problems.Add($"{label}: Links needs OnRecord with Privilege.Write.");
        if (draft.DeletesChildRows && !draft.Privilege.HasFlag(Privilege.Delete)) _problems.Add($"{label}: DeletesChildRows needs Privilege.Delete.");
        foreach (var name in draft.Lookups.Select(link => link.Name))
        {
            Column(label, draft.Table, name);
            if (draft.Writes.Contains(name)) _problems.Add($"{label}: '{name}' is in Writes and in Lookup. A lookup belongs only in Lookup.");
        }
    }

    private void LinkRules(CallDraft draft)
    {
        var label = draft.Label;
        foreach (var link in draft.Lookups.Concat(draft.Links))
        {
            Table(label, link.Table, "linked table");
            if (link.Rule is { } rule) RuleFits($"{label}, link {link.Name}", rule, TargetKind.Record, link.Table, input: draft.InputType);
            else if (draft.Rule is { } own && link.Table is not null) RuleFits($"{label}, link {link.Name} (rule of the {draft.Kind.ToString().ToLowerInvariant()})", own, TargetKind.Record, link.Table, input: draft.InputType, isBorrowed: true);
        }

        foreach (var twice in draft.Lookups.GroupBy(link => (link.Name, link.Table)).Concat(draft.Links.GroupBy(link => (link.Name, link.Table))).Where(group => group.Count() > 1).Select(group => group.Key))
            _problems.Add($"{label}: '{twice.Name}' to '{twice.Table}' is declared twice.");
        foreach (var link in draft.Links.Where(link => !Names.IsRelationship(link.Name))) _problems.Add($"{label}: '{link.Name}' is not the name of a relationship.");
        foreach (var name in draft.ChangesAccess.Where(name => !draft.Writes.Contains(name) && draft.Lookups.All(link => link.Name != name) && draft.Links.All(link => link.Name != name)))
            _problems.Add($"{label}: ChangesAccess names '{name}', which is not in Writes, Lookup or Links.");
    }

    private void ReservedColumns(CallDraft draft)
    {
        var label = draft.Label;
        var table = draft.Table;
        if (draft.Under is { } under)
        {
            Column(label, table, under.Column);
            Table(label, under.Table, "parent table");
            if (draft.Writes.Contains(under.Column) || draft.Lookups.Any(link => link.Name == under.Column)) _problems.Add($"{label}: '{under.Column}' is set by Under. Remove it from Writes and Lookup.");
        }

        if (table is not null && _stamps.TryGetValue(table, out var stamp))
        {
            foreach (var column in new[] { stamp.OnCreate, stamp.OnUpdate }.OfType<string>().Where(column => draft.Writes.Contains(column) || draft.Lookups.Any(link => link.Name == column) || draft.Under?.Column == column))
                _problems.Add($"{label}: '{column}' is filled by StampOriginator and cannot be written.");
        }
    }

    private PublicRule? Public(CallDraft draft)
    {
        var label = draft.Label;
        if (draft.PublicLimits is not { } limits)
        {
            if (draft.BotCheck is not null) _problems.Add($"{label}: BotCheck is only for public registrations.");
            return null;
        }

        if (draft.BodyKb is not null || draft.PerMinute is not null) _problems.Add($"{label}: a public registration has only PublicLimits. Remove Limits.");
        foreach (var (name, value) in new[]
        {
            (nameof(limits.BodyKb), limits.BodyKb), (nameof(limits.Seconds), limits.Seconds),
            (nameof(limits.PerAddressPerMinute), limits.PerAddressPerMinute), (nameof(limits.PerReferencePerHour), limits.PerReferencePerHour),
        })
        {
            if (value < 1) _problems.Add($"{label}: the public limit {name} must be 1 or more.");
        }

        return new PublicRule(limits, draft.Reference!, draft.BotCheck);
    }

    private FileRule? File(string label, string method, CallDraft draft)
    {
        if (draft.File is not var (maxMb, extensions))
        {
            if (draft.Inspection is not null) _problems.Add($"{label}: InspectFiles needs {method}.");
            if (draft.FileCheck is not null) _problems.Add($"{label}: ChecksFile needs {method}.");
            return null;
        }

        if (maxMb is < 1 or > 10_240) _problems.Add($"{label}: {method} needs a size from 1 to 10240 MB.");
        if (extensions is null || extensions.Length == 0) _problems.Add($"{label}: {method} needs the accepted types, such as \".pdf\".");
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var extension in extensions ?? [])
        {
            if (extension is null || !Extension().IsMatch(extension)) _problems.Add($"{label}: '{extension}' is not a file type. Write it as \".pdf\", in lower case.");
            else known.Add(extension);
        }

        Inspection(draft);
        return new FileRule(maxMb * 1024L * 1024L, known.ToFrozenSet(StringComparer.Ordinal), draft.FileCheck) { Inspection = draft.Inspection };
    }

    private void Inspection(CallDraft draft)
    {
        var label = draft.Label;
        if (draft.Inspection is { } inspection)
        {
            if (draft.FileCheck is null && (inspection.CheckTimeout is not null || inspection.HideCheckMessage))
                _problems.Add($"{label}: CheckTimeout and HideCheckMessage need ChecksFile.");
            CheckTime(inspection.ScanTimeout, nameof(inspection.ScanTimeout));
            CheckTime(inspection.CheckTimeout, nameof(inspection.CheckTimeout));
        }

        void CheckTime(TimeSpan? time, string option)
        {
            if (time < TimeSpan.FromSeconds(1) || time > OneHour) _problems.Add($"{label}: {option} must be from one second to one hour.");
        }
    }

    private TimeSpan RecordAge(TimeSpan? age) => age is { } limit && limit < _settings.MaxRecordAge ? limit : _settings.MaxRecordAge;

    private void Limits(string label, CallDraft draft)
    {
        if (draft.BodyKb is < 1 or > 102_400) _problems.Add($"{label}: Limits needs a body of 1 to 102400 KB.");
        if (draft.PerMinute < 1) _problems.Add($"{label}: Limits needs 1 or more calls a minute.");
        if (draft.MaxDecisionAge is { } age && (age < TimeSpan.Zero || age > OneHour)) _problems.Add($"{label}: MaxDecisionAge must be between zero and one hour.");
        if (draft.MaxRecordAge is { } record && (record < TimeSpan.Zero || record > OneHour)) _problems.Add($"{label}: MaxRecordAge must be between zero and one hour.");
        if (draft.TimeLimit is { } limit && (limit <= TimeSpan.Zero || limit > TimeSpan.FromDays(1))) _problems.Add($"{label}: TimeLimit must be more than zero and at most one day.");
    }

    // ---------------------------------------------------------------------------------------------------------------------
    // Rules
    // ---------------------------------------------------------------------------------------------------------------------

    private void RuleRequired(string label, string method, Rule? rule)
    {
        if (rule is null) _problems.Add($"{label}: {method} is required. Everything that is registered needs a rule.");
    }

    private const string PublicRules = "a public registration can use only Custom, Systems, Callers and WhereRow rules, and Where beside them, because nothing is known about a visitor.";

    private static bool KnowsContact(Rule rule) => rule.SelfAndParts().Any(part => part is BaselineRule or PathRule or RolesRule or SignedInRule or MayCreateRule);

    /// <remarks>
    /// <c>input</c>: Null where a rule sees no input: watching, scopes and files.<br/>
    /// <c>isBorrowed</c>: The rule of the registration, for a linked row that has none.<br/>
    /// <c>isExtra</c>: It is asked together with another rule, which is about the caller.
    /// </remarks>
    private void RuleFits(string label, Rule rule, TargetKind target, string? table, bool ownerAllowed = false, Type? input = null, bool isBorrowed = false, bool isExtra = false)
    {
        if (!isExtra && !rule.IsAboutCaller)
            _problems.Add($"{label}: {rule} can let anybody pass, because Where and WhereRow say nothing about the caller. Combine them with a rule about the caller in Rule.All.");
        foreach (var part in rule.SelfAndParts()) RulePart(label, part, target, input, isBorrowed);

        if (!ownerAllowed && rule.Contains<OwnerRule>()) _problems.Add($"{label}: Owner is only for watching, cancelling and answering a job.");
        if (!_contractOnly) PathTargets(label, rule, target, table);

        if (target is TargetKind.None && (rule.Contains<BaselineRule>() || rule.Contains<PathRule>()))
            _problems.Add($"{label}: Baseline and Path decide about rows, and there is no row here. Use OnRecord, OnList or OnCreate.");
    }

    private void RulePart(string label, Rule part, TargetKind target, Type? input, bool isBorrowed)
    {
        if (part is IInputRule { Input: { } needed } && input?.IsAssignableTo(needed) != true)
            _problems.Add(input is null ? $"{label}: {part} reads an input, and this rule sees none." : $"{label}: {part} reads {needed.Name}, but the input is {input.Name}.");
        if (part is WhereRowRule other) Table($"{label}, {part}", other.Table, "table");
        if (part is MayCreateRule create)
        {
            Table($"{label}, {part}", create.Table, "table");
            if (create.Lookup is not null && target is not TargetKind.Record) _problems.Add($"{label}: {part} creates the row below a record, so it needs OnRecord with an ID.");
        }

        if (part is not WhereRule) return;
        if (isBorrowed) _problems.Add($"{label}: {part} is a condition on the row of the registration and not on the linked one. Give the link a rule of its own.");
        else if (target is TargetKind.None or TargetKind.Create) _problems.Add($"{label}: {part} is about a row that exists, and there is none here. For a parent use Rule.WhereRow.");
    }

    private void PathTargets(string label, Rule rule, TargetKind target, string? table)
    {
        foreach (var name in rule.SelfAndParts().OfType<PathRule>().Select(path => path.Name))
        {
            if (!_settings.AccessPaths.TryGetValue(name, out var settings)) _problems.Add($"{label}: the access path '{name}' is not in Portaqor:AccessPaths.");
            else if (target is not TargetKind.None && settings.Target != table) _problems.Add($"{label}: the access path '{name}' leads to '{settings.Target}', not to '{table}'.");
        }
    }

    // ---------------------------------------------------------------------------------------------------------------------
    // Live updates, other systems, schedules
    // ---------------------------------------------------------------------------------------------------------------------

    private ScopeDefinition? Scope(ScopeDraft draft)
    {
        var label = $"scope {draft.Name}";
        Report(label, draft.Problems);
        var sites = Sites(label, draft.Sites);
        RuleRequired(label, "Allow", draft.Rule);
        var target = ScopeTarget(label, draft);
        var details = ViewerDetails(label, draft);
        var conversation = Conversation(label, draft);
        ScopeLimits(label, draft);
        PresenceTiming(label, draft, conversation);
        var announces = draft.AnnouncesPresence || draft.AnnouncesDetails;
        var continuity = conversation is not null || draft.Details is not null || _registered.States.Any(state => state.Scope == draft.Name && state.Options.EndsWithPresence);
        LeaveAfter(label, draft, conversation, announces, continuity);

        if (draft.Rule is null) return null;
        RuleFits(label, draft.Rule, target, draft.Table);
        return new ScopeDefinition
        {
            Name = draft.Name,
            Conversation = conversation,
            Presence = draft.Presence == PresenceMode.Off && conversation is not null ? PresenceMode.Counts : draft.Presence,
            MaxDecisionAge = draft.MaxDecisionAge,
            RecheckEvery = draft.RecheckEvery,
            AnnouncesPresence = announces,
            AnnouncesDetails = draft.AnnouncesDetails,
            MaxDetailBytes = draft.MaxDetailBytes,
            PollLifetime = draft.PollPresence?.Foreground ?? TimeSpan.FromSeconds(15),
            HiddenPollLifetime = draft.PollPresence?.Hidden ?? TimeSpan.FromSeconds(90),
            NeedsContinuity = continuity,
            Details = details,
            ViewerRoles = draft.ViewerRoles is { } selected ? [.. Set(selected.Names).Order(StringComparer.Ordinal)] : [],
            ViewerRoleAge = draft.ViewerRoles?.MaxAge ?? TimeSpan.Zero,
            LeaveAfter = draft.LeaveAfter ?? (draft.Details is null && !continuity ? ScopeDefinition.DefaultLeave : ScopeDefinition.DefaultLeaveWithDetails),
            Data = new DataRules
            {
                Label = label, Rule = draft.Rule, Target = target, Table = draft.Table, MaxRecordAge = RecordAge(draft.MaxRecordAge),
                Named = draft.Table is null ? Privilege.None : Privilege.Read, Also = draft.Also ?? Privilege.None,
            },
            Sites = sites,
            SharedWith = OtherSites(label, draft.SharedWith, sites),
        };
    }

    private TargetKind ScopeTarget(string label, ScopeDraft draft)
    {
        if (draft.Table is null == draft.Reason is null) _problems.Add($"{label}: use exactly one of OnRecord and WithoutRecord.");
        else if (draft.Table is null && string.IsNullOrWhiteSpace(draft.Reason)) _problems.Add($"{label}: WithoutRecord needs a reason.");
        if (draft.Table is not null) Table(label, draft.Table, "table");
        var target = draft.Table is null ? TargetKind.None : TargetKind.Record;
        if (draft.Also is not null && draft.Table is null) _problems.Add($"{label}: RequiresAlso needs OnRecord, because it asks about a row.");
        else Also(label, draft.Also, target, draft.Rule);
        return target;
    }

    private InputContract? ViewerDetails(string label, ScopeDraft draft)
    {
        var details = draft.Details is null ? null : Input($"{label}, Details", draft.Details);
        if (draft.Details is not null && draft.Presence is not PresenceMode.Viewers) _problems.Add($"{label}: Details needs TrackPresence(includeContactIds: true), because it says something about each contact.");
        if (draft.ViewerRoles is { } roles)
        {
            if (draft.Details is null) _problems.Add($"{label}: ViewerRoles needs Details to read individual viewers.");
            if (roles.MaxAge < TimeSpan.Zero || roles.MaxAge > OneHour) _problems.Add($"{label}: ViewerRoles takes a maximum age from zero to one hour.");
            if (roles.Names.Length is < 1 or > 64 || roles.Names.Any(name => string.IsNullOrWhiteSpace(name) || name.Contains('\0')))
                _problems.Add($"{label}: ViewerRoles takes 1 to 64 non-empty web role names.");
        }
        return details;
    }

    private ConversationDefinition? Conversation(string label, ScopeDraft draft)
    {
        if (draft.Conversation is not { } chat || Input($"{label}, Conversations", chat.Message) is not { } message) return null;
        if (chat.Keep is < 1 or > 100) _problems.Add($"{label}: Conversations keeps 1 to 100 messages.");
        if (chat.Idle < TimeSpan.FromSeconds(1) || chat.Idle > TimeSpan.FromHours(24)) _problems.Add($"{label}: Conversations takes an idle time from one second to 24 hours.");
        if (chat.Options.Problem(chat.Keep, chat.Idle) is { } problem) _problems.Add($"{label}: Conversations: {problem}");
        return new ConversationDefinition(message, chat.Keep, chat.Idle, chat.Options, chat.Choose);
    }

    private void ScopeLimits(string label, ScopeDraft draft)
    {
        if (draft.MaxDecisionAge is { } age && (age < TimeSpan.Zero || age > OneHour)) _problems.Add($"{label}: MaxDecisionAge must be between zero and one hour.");
        if (draft.MaxRecordAge is { } record && (record < TimeSpan.Zero || record > OneHour)) _problems.Add($"{label}: MaxRecordAge must be between zero and one hour.");
        if (draft.RecheckEvery is { } every && (every < TimeSpan.FromSeconds(1) || every > OneHour)) _problems.Add($"{label}: RecheckEvery must be between one second and one hour.");
        if (draft.MaxDetailBytes is < 1 or > Echo.PresenceEndpoint.MostBytes) _problems.Add($"{label}: Details takes 1 to 1024 bytes.");
    }

    private void PresenceTiming(string label, ScopeDraft draft, ConversationDefinition? conversation)
    {
        if (draft.PollPresence is { } poll)
        {
            if (draft.Presence == PresenceMode.Off && conversation is null) _problems.Add($"{label}: PollPresenceFor needs TrackPresence or Conversations.");
            if (!ValidPoll(poll.Foreground, 15) || !ValidPoll(poll.Hidden, 90))
                _problems.Add($"{label}: PollPresenceFor takes zero or 1 to 15 seconds in the foreground and zero or 1 to 90 seconds when hidden.");
        }
    }

    private void LeaveAfter(string label, ScopeDraft draft, ConversationDefinition? conversation, bool announces, bool continuity)
    {
        if (draft.LeaveAfter is { } leave)
        {
            if (!announces && !continuity) _problems.Add($"{label}: LeaveAfter needs TrackPresence(announceChanges: true), Details, Conversations or state tied to presence. Without them a closed page is gone at once.");
            var limit = conversation is null ? 30 : 300;
            if (!ValidPoll(leave, limit)) _problems.Add($"{label}: LeaveAfter takes zero or 1 to {limit} seconds.");
        }
    }

    private static bool ValidPoll(TimeSpan time, int max) => time == TimeSpan.Zero || time >= TimeSpan.FromSeconds(1) && time <= TimeSpan.FromSeconds(max);

    private MessageDefinition? Message(MessageDraft draft, Dictionary<string, ScopeDefinition> known)
    {
        var (name, type, scopes, isBroadcast, delivery) = draft;
        var lifetime = draft.Lifetime;
        var label = $"message {name}";
        if (!draft.Replay && delivery == LiveDelivery.OneActiveTab) _problems.Add($"{label}: WithoutReplay cannot be combined with a queued notification.");
        if (!Enum.IsDefined(delivery)) _problems.Add($"{label}: delivery must be AllTabs or OneActiveTab.");
        var maximum = delivery == LiveDelivery.OneActiveTab ? _settings.Retention.Notifications : _settings.Retention.StreamEvents;
        if (lifetime < TimeSpan.FromSeconds(1) || (!_contractOnly && lifetime > maximum)) _problems.Add($"{label}: KeptFor must be between one second and {maximum}.");
        foreach (var scope in scopes.Where(scope => !known.ContainsKey(scope))) _problems.Add($"{label}: the scope '{scope}' is not registered, or has a problem of its own.");
        return Output(label, type) is { } content ? new MessageDefinition(name, content, Set(scopes), isBroadcast, delivery, lifetime, draft.Replay, draft.IncludeVisitors, draft.NamedRecipientsOnly) : null;
    }

    private StateDefinition? State(StateDraft draft, Dictionary<string, ScopeDefinition> known)
    {
        var (name, type, scope) = draft;
        var expiresAfter = draft.Options.ExpiresAfter;
        var label = $"state {name}";
        if (expiresAfter < TimeSpan.FromSeconds(1) || expiresAfter > TimeSpan.FromDays(1)) _problems.Add($"{label}: it must expire after one second to one day.");
        var content = Output(label, type);
        ScopeDefinition? definition = null;
        if (scope is not null && !known.TryGetValue(scope, out definition))
            _problems.Add($"{label}: the scope '{scope}' is not registered, or has a problem of its own.");
        else if (draft.Options.EndsWithPresence && definition is not { Presence: not PresenceMode.Off, SharedWith.Count: 0 })
            _problems.Add($"{label}: EndsWithPresence needs TrackPresence on a scope without SharedWith.");
        var shared = definition is { SharedWith.Count: > 0 };
        var options = draft.Options.ForScope(scope is null, shared);
        if (options.MaxKept is < 1 or > 100) _problems.Add($"{label}: MaxKept must be from 1 to 100.");
        if (options.MaxValueBytes is < 1 or > Echo.EventPublisher.MostBytes) _problems.Add($"{label}: MaxValueBytes must be from 1 to 65536.");
        ValidateStateOptions(label, options, scope is null, shared);
        return content is null ? null : new StateDefinition(name, content, definition, options);
    }

    private void ValidateStateOptions(string label, StateOptions options, bool serverOnly, bool shared)
    {
        if (options.RequireAudience && options.HasListLimit)
            _problems.Add($"{label}: omit MaxKept with RequireAudience because list additions have no audience.");
        if (shared && (options.RequireAudience || options.IncludeAuthor))
            _problems.Add($"{label}: a state audience needs a site-local scope.");
        if (options.AllowRoleAudience && (options.EndsWithPresence || shared))
            _problems.Add($"{label}: AllowRoleAudience cannot be true with EndsWithPresence or SharedWith.");
        if (serverOnly && options.AnnounceChanges)
            _problems.Add($"{label}: AnnounceChanges cannot be true on server-only state.");
        if (options.ExportValueType && !options.AnnounceChanges)
            _problems.Add($"{label}: ExportValueType requires a scope with AnnounceChanges.");
    }

    private ServiceDefinition? Service(string name, ServiceSignIn signIn, ServiceLimits? limits)
    {
        var label = $"service {name}";
        if (!_settings.Services.TryGetValue(name, out var settings))
        {
            _problems.Add($"{label}: Portaqor:Services:{name} is required, with at least the Url.");
            return null;
        }

        if (limits is not null) settings = SettingsLoader.WithLimits(settings, limits, label, _problems);
        if (ServiceAuthentication(label, settings, signIn) is not { } resolved) return null;
        ServiceCredentials(label, settings, resolved);

        var questions = Questions(label, name, settings);
        var changes = Changes(label, name, settings);
        foreach (var both in questions.Where(question => changes.Contains(ServiceTarget.Change(question.Split('?')[0]))))
            _problems.Add($"{label}: '{both}' is in Asks and in Changes.");
        return new ServiceDefinition(name, resolved, settings, questions.ToFrozenSet(StringComparer.Ordinal), changes.ToFrozenSet(StringComparer.OrdinalIgnoreCase));
    }

    private ServiceSignIn? ServiceAuthentication(string label, ServiceSettings settings, ServiceSignIn signIn)
    {
        if (signIn.Kind is not ServiceSignInKind.Settings)
        {
            // Without this an operator could believe that the setting decides.
            if (settings.SignIn is not null) Ignored("SignIn");
            if (settings.KeyHeader is not null) Ignored("KeyHeader");
            return signIn;
        }

        if (settings.SignIn is not { } chosen)
        {
            MissingCredential(label, settings.Path, "SignIn");
            return null;
        }

        // The settings have reported it.
        if (!Enum.IsDefined(chosen)) return null;
        if (signIn.Allowed is { } allowed && !allowed.Contains(chosen))
        {
            _problems.Add($"{settings.Path}:SignIn: {chosen} is not allowed for {label}. Choose one of {string.Join(", ", allowed)}.");
            return null;
        }

        signIn = signIn.Choose(chosen, settings.KeyHeader);
        if (signIn.Kind is ServiceSignInKind.ApiKey && signIn.Header is null)
        {
            MissingCredential(label, settings.Path, "KeyHeader");
            return null;
        }

        if (signIn.Kind is not ServiceSignInKind.ApiKey && settings.KeyHeader is not null) _problems.Add($"{settings.Path}:KeyHeader is only for SignIn ApiKey.");
        return signIn;

        void Ignored(string key) => _problems.Add($"{settings.Path}:{key} has no effect, because the code of the host fixes the sign-in of the {label}. Remove it, or register the service with ServiceSignIn.FromSettings().");
    }

    private void MissingCredential(string label, string path, string key) =>
        _problems.Add($"{path}:{key} is required for the sign-in of the {label}.");

    private void ServiceCredentials(string label, ServiceSettings settings, ServiceSignIn signIn)
    {
        switch (signIn.Kind)
        {
            case ServiceSignInKind.ApiKey:
                if (!Names.IsHeader(signIn.Header)) _problems.Add($"{label}: '{signIn.Header}' is not a header name.");
                else if (!ServiceSignInHandler.AcceptsHeader(signIn.Header!)) _problems.Add($"{settings.Path}: the header '{signIn.Header}' cannot carry an API key.");
                if (!settings.Key.IsSet) MissingCredential(label, settings.Path, "Key");
                else if (!ServiceSignInHandler.AcceptsKey(settings.Key.Value)) _problems.Add($"{settings.Key.Path} must be a nonblank header value with printable ASCII characters.");
                break;
            case ServiceSignInKind.ClientCredentials:
                if (settings.TokenUrl is null) MissingCredential(label, settings.Path, "TokenUrl");
                if (settings.ClientId is null) MissingCredential(label, settings.Path, "ClientId");
                if (settings.ClientSecret.IsSet == settings.Certificate is not null) _problems.Add($"{settings.Path}: exactly one of ClientSecret and Certificate is required for client credentials.");
                break;
            case ServiceSignInKind.ManagedIdentity:
                if (settings.Scope is null) MissingCredential(label, settings.Path, "Scope");
                break;
        }
    }

    private HashSet<string> Questions(string label, string name, ServiceSettings settings)
    {
        var questions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, paths) in _registered.Questions.Where(question => question.Service == name))
        {
            if (paths.Length == 0) _problems.Add($"{label}: Asks needs at least one path.");
            foreach (var path in paths)
            {
                if (ServiceTarget.Question(settings.Url, path) is { } question) questions.Add(question);
                else _problems.Add($"{label}: Asks cannot use '{path}'. Write one path below the registered address as it is sent, such as 'versions', without a leading '/', '..' or placeholders and with special characters escaped.");
            }
        }
        return questions;
    }

    private HashSet<string> Changes(string label, string name, ServiceSettings settings)
    {
        var changes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, paths) in _registered.ChangingPaths.Where(change => change.Service == name))
        {
            if (paths.Length == 0) _problems.Add($"{label}: Changes needs at least one path.");
            foreach (var path in paths)
            {
                if (path?.Contains('?') is not true && ServiceTarget.Question(settings.Url, path) is { } change) changes.Add(ServiceTarget.Change(change));
                else _problems.Add($"{label}: Changes cannot use '{path}'. Write one path below the registered address, such as 'start-copy', without a leading '/', '..', placeholders or a query string and with special characters escaped.");
            }
        }
        return changes;
    }

    private CallerDefinition? Caller(CallerDraft draft, Dictionary<string, JobDefinition> jobs)
    {
        var label = $"caller {draft.Name}";
        Report(label, draft.Problems);
        var sites = OneEnvironment(label, draft.Sites);
        if (draft.Events.Count == 0) _problems.Add($"{label}: register at least one event.");
        if (draft.Name == WorkNames.EndedOriginator) _problems.Add($"{label}: Portaqor uses this name for the work after the end of a job. Choose another one.");
        if (draft.Name == WorkNames.WebhookOriginator) _problems.Add($"{label}: Portaqor uses this name for the jobs that send webhooks. Choose another one.");
        if (!_settings.Callers.TryGetValue(draft.Name, out var settings))
        {
            _problems.Add($"{label}: Portaqor:Callers:{draft.Name} is required, with the credential of the caller.");
            return null;
        }

        CallerCredentials(label, draft, settings);
        var events = new Dictionary<string, EventDefinition>(StringComparer.Ordinal);
        foreach (var entry in draft.Events)
        {
            var eventLabel = $"{label}, event {entry.Name}";
            Name(eventLabel, entry.Name);
            if (entry.Starts is { } start && SystemJob(eventLabel, start.Job, new Originator(OriginatorKind.System, Name: draft.Name), sites, jobs) is { } job
                && job.Input.Type != start.Input)
                _problems.Add($"{eventLabel}: '{job.Name}' expects input of type {job.Input.Type.Name}. Starts gives it {start.Input.Name}.");
            if (Event(eventLabel, entry) is not { } definition) continue;
            // It answers like an event that does not exist. An accepted one that nobody works on would be lost.
            if (entry.Starts is { } off && JobDisabled(off.Job)) _disabledLabels.Add(eventLabel);
            else Add(events, entry.Name, definition, eventLabel);
        }

        return new CallerDefinition(draft.Name, draft.SignIn, settings, sites, Freeze(events));
    }

    private void CallerCredentials(string label, CallerDraft draft, CallerSettings settings)
    {
        switch (draft.SignIn.Kind)
        {
            case CallerSignInKind.ApiKey:
                if (!Names.IsHeader(draft.SignIn.Header)) _problems.Add($"{label}: '{draft.SignIn.Header}' is not a header name.");
                if (!settings.KeyHashes.IsSet) MissingCredential(label, settings.Path, "KeyHashes");
                break;
            case CallerSignInKind.OAuth:
                if (settings.Issuer is null) MissingCredential(label, settings.Path, "Issuer");
                if (settings.Audience is null) MissingCredential(label, settings.Path, "Audience");
                if (settings.ClientIds.Count == 0) MissingCredential(label, settings.Path, "ClientIds");
                break;
            default:
                if (!settings.Secrets.IsSet) MissingCredential(label, settings.Path, "Secrets");
                else if (draft.SignIn.Kind is CallerSignInKind.StandardWebhooks && settings.Secrets.Values.Any(secret => !SettingsLoader.IsWebhookSecret(secret)))
                    _problems.Add($"{settings.Path}:Secrets must be 'whsec_' followed by Base64 of 24 to 64 bytes.");
                break;
        }
    }

    private JobDefinition? SystemJob(string label, string name, Originator originator, List<SiteRuntime> sites, Dictionary<string, JobDefinition> jobs)
    {
        if (!jobs.TryGetValue(name, out var job))
        {
            _problems.Add($"{label}: the job '{name}' is not registered, or has a problem of its own.");
            return null;
        }

        var schedule = originator.Kind is OriginatorKind.Schedule;
        if ((schedule && !job.Data.Rule.Contains<SystemsRule>()) || !CanStart(job.Data.Rule, originator))
            _problems.Add(schedule ? $"{label}: the start rule of the job '{name}' must accept Rule.Systems()." : $"{label}: this caller cannot start the job '{name}'.");
        if (job.File is not null) _problems.Add($"{label}: the job '{name}' needs a file, which {(schedule ? "a schedule" : "an event")} cannot give.");
        foreach (var site in sites.Where(site => !job.Sites.Contains(site))) _problems.Add($"{label}: the job '{name}' does not exist on the site '{site.Name}'.");
        return job;
    }

    // Reject impossible registrations. The worker always evaluates the full rule with the actual input.
    private static bool CanStart(Rule rule, Originator caller) => rule switch
    {
        SystemsRule or CustomRule { Advice: null } => true,
        CallersRule callers => callers.Allows(caller),
        AllRule all => all.Parts.All(part => CanStart(part, caller)),
        AnyRule any => any.Parts.Any(part => CanStart(part, caller)),
        _ => false,
    };

    private EventDefinition? Event(string label, EventDraft draft)
    {
        Report(label, draft.Problems);
        var handler = draft.Handler ?? draft.Starts?.Handler;
        if (handler is null || (draft.Handler is not null && draft.Starts is not null)) _problems.Add($"{label}: choose exactly one of Handle or Starts.");
        EventSender(label, draft);
        EventId(label, draft);
        if (draft.Attempts < 1) _problems.Add($"{label}: Attempts must be 1 or more.");
        if (draft.TimeLimit is { } limit && (limit <= TimeSpan.Zero || limit > TimeSpan.FromDays(1))) _problems.Add($"{label}: TimeLimit must be more than zero and at most one day.");
        if (Input(label, draft.Type) is not { } input || handler is null) return null;
        if (draft.Table is not null && !Names.IsColumn(draft.Table)) _problems.Add($"{label}: expected a table logical name such as smp_case.");
        var action = ActionDefinition(label, draft);

        return new EventDefinition
        {
            Name = draft.Name,
            Caller = draft.Caller.Name,
            BodyLimit = draft.BodyKb * 1024,
            FailureDisclosure = draft.FailureDisclosure,
            Input = input,
            IdField = draft.IdField,
            IdHeader = draft.IdHeader,
            IsDataverse = draft.IsDataverse,
            IsPlugin = draft.IsPlugin,
            Table = draft.Table,
            Action = action,
            IgnoresOwnChanges = draft.IgnoresOwnChanges,
            Starts = draft.Starts?.Job,
            MaxFailures = draft.Attempts ?? 5,
            TimeLimit = draft.TimeLimit ?? OneHour,
            Logs = draft.Logs,
            Handler = handler,
        };
    }

    private void EventSender(string label, EventDraft draft)
    {
        var kind = draft.Caller.SignIn.Kind;
        if (draft.IsPlugin)
        {
            if (kind is not (CallerSignInKind.ApiKey or CallerSignInKind.OAuth))
                _problems.Add($"{label}: DataversePlugin requires CallerSignIn.ApiKey or CallerSignIn.OAuth.");
        }
        else if (draft.IsDataverse && kind is not CallerSignInKind.ApiKey) _problems.Add($"{label}: a Dataverse webhook can only send a key in a header. Use CallerSignIn.ApiKey.");
    }

    private void EventId(string label, EventDraft draft)
    {
        var hasOwnId = draft.IsDataverse || draft.Caller.SignIn.Kind is CallerSignInKind.StandardWebhooks;
        var named = (draft.IdField is null ? 0 : 1) + (draft.IdHeader is null ? 0 : 1);
        if (hasOwnId && named > 0) _problems.Add($"{label}: the event ID is known here. Remove EventId and EventIdHeader.");
        if (!hasOwnId && named != 1) _problems.Add($"{label}: say where the event ID is, with exactly one of EventId and EventIdHeader. Without it a repeated event would run twice.");
        if (draft.IdHeader is { } header)
        {
            if (!Names.IsHeader(header)) _problems.Add($"{label}: '{header}' is not a header name.");
            else if (header.Equals(draft.Caller.SignIn.Header, StringComparison.OrdinalIgnoreCase)
                || header.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                || header.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
                || header.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                _problems.Add($"{label}: EventIdHeader is stored with the job. Choose a separate header that carries no credential.");
        }
    }

    private DataverseActionDefinition? ActionDefinition(string label, EventDraft draft)
    {
        if (draft.ActionMessage is not { } message) return null;
        if (!Names.IsRelationship(message)) _problems.Add($"{label}: expected a Dataverse message name such as smp_RequestReview.");
        var contract = PortaqorJson.Lenient.GetTypeInfo(draft.Type);
        if (contract.Kind != System.Text.Json.Serialization.Metadata.JsonTypeInfoKind.Object)
            _problems.Add($"{label}: DataverseAction needs an object with declared input parameters.");
        return new DataverseActionDefinition(message, contract.Properties.Select(property => property.Name).ToFrozenSet(StringComparer.Ordinal));
    }

    private WebhookDefinition? Webhook(string type, Type payload) => Output($"webhook {type}", payload) is { } content
        ? new WebhookDefinition(type, content, [.. _settings.WebhookEndpoints.Values.Where(endpoint => endpoint.Types.Contains(type))])
        : null;

    private void Endpoints()
    {
        var types = _registered.Webhooks.Select(webhook => webhook.Type).ToHashSet(StringComparer.Ordinal);
        foreach (var endpoint in _settings.WebhookEndpoints.Values)
        {
            foreach (var type in endpoint.Types.Where(type => !types.Contains(type))) _problems.Add($"{endpoint.Path}:Types names '{type}', which is not a registered webhook.");
            foreach (var site in endpoint.Sites.Where(site => _sites.Find(site) is null)) _problems.Add($"{endpoint.Path}:Sites names '{site}', which is not configured.");
        }
    }

    private ScheduleDefinition? Schedule(ScheduleDraft draft, Dictionary<string, JobDefinition> jobs)
    {
        var label = $"schedule {draft.Name}";
        Report(label, draft.Problems);
        var sites = OneEnvironment(label, draft.Sites);
        if (!Enum.IsDefined(draft.Missed)) _problems.Add($"{label}: MissedRuns must be Skip or RunOnce.");
        if (draft.Grace is { } grace)
        {
            if (grace <= TimeSpan.Zero) _problems.Add($"{label}: StartWithin must be more than zero.");
            if (draft.Missed is Missed.RunOnce) _problems.Add($"{label}: StartWithin cannot limit Missed.RunOnce. Use Missed.Skip or remove StartWithin.");
        }

        var cron = Cron(label, draft.Cron);
        var zone = TimeZone(label, draft.TimeZone);
        if (draft.Job is null)
        {
            _problems.Add($"{label}: Starts is required.");
            return null;
        }

        if (SystemJob(label, draft.Job, new Originator(OriginatorKind.Schedule, Name: draft.Name), sites, jobs) is not { } job) return null;
        if (job.Data.Target is TargetKind.FoundRecord)
            _problems.Add($"{label}: the job '{job.Name}' must use OnRecord with an ID selector so the schedule can store the row before the worker checks access.");
        byte[]? input = null;
        try
        {
            job.Input.Validate(draft.Input ?? throw new InvalidOperationException("The input is null."), _services);
            input = job.Input.Write(draft.Input);
            // Refuse a key that is too long.
            job.SingleKeyOf(draft.Input);
            job.LockOf(draft.Input);
        }
        catch (Exception exception) when (exception is PortaqorException or InvalidOperationException)
        {
            _problems.Add($"{label}: the input does not fit the job '{job.Name}': {exception.Message}");
        }

        if (JobDisabled(job.Name))
        {
            _disabledLabels.Add(label);
            return null;
        }

        return cron is null || zone is null || input is null ? null
            : new ScheduleDefinition(draft.Name, draft.Cron, cron, zone, job.Name, job.Version, job.MaxFailures, input, draft.Missed, sites)
            {
                Grace = draft.Grace ?? ScheduleDefinition.DefaultGrace,
            };
    }

    private CatchUpDefinition? CatchUp(CatchUpDraft draft, Dictionary<string, ScheduleDefinition> schedules)
    {
        var label = $"catch-up {draft.Name}";
        Report(label, draft.Problems);
        var sites = OneEnvironment(label, draft.Sites);
        Table(label, draft.Table, "table");
        if (draft.Reads.Count == 0) _problems.Add($"{label}: Reads is required.");
        foreach (var column in draft.Reads) Column(label, draft.Table, column);
        if (draft.Handler is null) _problems.Add($"{label}: Handle is required.");
        var cron = draft.Cron is null ? null : Cron(label, draft.Cron);
        if (draft.Cron is null) _problems.Add($"{label}: Every is required.");
        var zone = TimeZone(label, draft.TimeZone);
        if (cron is null || zone is null || draft.Handler is null) return null;
        var definition = new CatchUpDefinition(draft.Name, draft.Table, Set(draft.Reads), sites, draft.Handler);
        // The colon keeps it apart from the schedules of the consumer. A missed run is covered by the next one.
        schedules.TryAdd(definition.JobType, new ScheduleDefinition(definition.JobType, draft.Cron!, cron, zone, definition.JobType, CatchUpDefinition.JobVersion, 5, null, Missed.RunOnce, sites));
        return definition;
    }

    private CronExpression? Cron(string label, string cron)
    {
        if (cron is not null && CronExpression.TryParse(cron, CronFormat.Standard, out var expression)) return expression;
        _problems.Add($"{label}: '{cron}' is not a five-field cron expression.");
        return null;
    }

    private TimeZoneInfo? TimeZone(string label, string zone)
    {
        if (zone is not null && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var info)) return info;
        _problems.Add($"{label}: the time zone '{zone}' is not known on this machine. Use an IANA name such as Europe/Kyiv, and an image with tzdata.");
        return null;
    }

    // ---------------------------------------------------------------------------------------------------------------------
    // Fields, stamps, access paths
    // ---------------------------------------------------------------------------------------------------------------------

    private InformationField? Information(string name, int maxLength, string? pattern, bool mayContainIds)
    {
        var label = $"additional information {name}";
        if (maxLength is < 1 or > 2000) _problems.Add($"{label}: the longest value must be 1 to 2000 characters.");
        try
        {
            var regex = pattern is null ? null : new Regex($@"\A(?:{pattern})\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
            return new InformationField(name, maxLength, regex, mayContainIds);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            _problems.Add($"{label}: the pattern is not valid, or needs backtracking, which is not allowed.");
            return null;
        }
    }

    private void Stamp(StampDefinition stamp)
    {
        var label = $"StampOriginator({stamp.Table})";
        if (Table(label, stamp.Table, "table") is null) return;
        if (stamp.OnCreate is null && stamp.OnUpdate is null) _problems.Add($"{label}: name at least one column.");
        foreach (var column in new[] { stamp.OnCreate, stamp.OnUpdate }.OfType<string>()) Column(label, stamp.Table, column);
        Add(_stamps, stamp.Table, stamp, label);
    }

    private ContactCardDefinition? ContactCards()
    {
        const string label = "ContactCards";
        if (_registered.ContactColumns.Count == 0) return null;
        if (_registered.ContactColumns.Count > 1) _problems.Add($"{label} is registered {_registered.ContactColumns.Count} times. Name all columns at once.");
        var (columns, options) = _registered.ContactColumns[0];
        var maxAge = options.MaxAge;
        if (columns.Length == 0) _problems.Add($"{label}: name at least one column.");
        foreach (var column in columns) Column(label, "contact", column);
        if (maxAge < TimeSpan.FromSeconds(1) || maxAge > OneHour) _problems.Add($"{label}: the age must be from one second to one hour.");
        if (options.MaxContacts is < 1 or > Threshold.ContactCards.Most) _problems.Add($"{label}: MaxContacts must be from 1 to 5000.");
        if (options.BatchSize is < 1 or > Threshold.ContactReader.Most) _problems.Add($"{label}: BatchSize must be from 1 to 400.");
        if (options.Capacity is < 1 or > 10_000) _problems.Add($"{label}: Capacity must be from 1 to 10000.");
        return new ContactCardDefinition(Set(columns), options);
    }

    private void AccessPaths()
    {
        foreach (var path in _settings.AccessPaths.Values)
        {
            Table(path.Path, path.Target, "target");
            var conditions = path.Steps.SelectMany(step => step.Where.Select(condition => (step.To, condition.Column)));
            foreach (var condition in conditions.Where(item => ProtectedNames.IsSecretColumn(item.To, item.Column)))
                _problems.Add($"{path.Path}: the column '{condition.Column}' is never used.");
        }
    }

    // ---------------------------------------------------------------------------------------------------------------------
    // Names, tables, columns, sites, types
    // ---------------------------------------------------------------------------------------------------------------------

    private void Name(string label, string name)
    {
        if (!Names.IsRegistration(name)) _problems.Add($"{label}: '{name}' is not a valid name. Use {Names.RegistrationForm}.");
    }

    private string? Table(string label, string? table, string what, bool isJoined = false)
    {
        if (!Names.IsColumn(table)) _problems.Add($"{label}: '{table}' is not the logical name of a {what}. Use {Names.ColumnForm}.");
        else if (ProtectedNames.IsHiddenTable(table!)) _problems.Add($"{label}: the {what} '{table}' holds credentials or permissions and is never exposed.");
        else if (!isJoined && ProtectedNames.IsStaffTable(table!)) _problems.Add($"{label}: the {what} '{table}' can only be joined, with ReadsFrom, and only for its name.");
        else return table;
        return null;
    }

    private void Column(string label, string? table, string column)
    {
        if (!Names.IsColumn(column)) _problems.Add($"{label}: '{column}' is not the logical name of a column. Use {Names.ColumnForm}.");
        else if (table is not null && ProtectedNames.IsSecretColumn(table, column)) _problems.Add($"{label}: the column '{column}' of '{table}' is never read or written.");
    }

    private FrozenSet<SiteRuntime> Sites(string label, string[]? names)
    {
        if (names is null) return _sites.Sites.ToFrozenSet();
        if (names.Length == 0) _problems.Add($"{label}: OnSites needs at least one site.");
        return [.. Find(label, names)];
    }

    private IEnumerable<SiteRuntime> Find(string label, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            if (name is not null && _sites.Find(name) is { } site) yield return site;
            else _problems.Add($"{label}: the site '{name}' is not configured.");
        }
    }

    /// <summary>In the order of the registration, because the work belongs to the first.</summary>
    private List<SiteRuntime> OneEnvironment(string label, string[]? names)
    {
        if (names is null && _sites.Environments.Count > 1) _problems.Add($"{label}: OnSites is required, because there are several environments.");
        else if (names is { Length: 0 }) _problems.Add($"{label}: OnSites needs at least one site.");
        List<SiteRuntime> sites = names is null ? [.. _sites.Sites] : [.. Find(label, names).Distinct()];
        if (names is not null && sites.Select(site => site.Environment).Distinct().Count() > 1) _problems.Add($"{label}: all sites must be in one environment.");
        return sites;
    }

    private FrozenSet<SiteRuntime> OtherSites(string label, string[] names, FrozenSet<SiteRuntime> own)
    {
        List<SiteRuntime> others = [.. Find($"{label}, SharedWith", names)];
        foreach (var site in others.Where(site => own.All(owner => owner.Environment != site.Environment)))
            _problems.Add($"{label}: SharedWith names the site '{site.Name}', which is in another environment.");
        return [.. others];
    }

    private InputContract? Input(string label, Type type) => Contract(_inputs, label, type, static type => new InputContract(type));

    private OutputContract? Output(string label, Type type) => Contract(_outputs, label, type, static type => new OutputContract(type));

    private T? Contract<T>(Dictionary<Type, T?> known, string label, Type type, Func<Type, T> create) where T : class
    {
        try
        {
            if (known.TryGetValue(type, out var contract)) return contract;
            contract = create(type);
            known.Add(type, contract);
            return contract;
        }
        catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            _problems.Add($"{label}: the type {type.Name} cannot be used: {exception.Message}");
            return null;
        }
    }

    private Dictionary<string, TDefinition> Collect<TDraft, TDefinition>(
        IReadOnlyList<TDraft> drafts, Func<TDraft, TDefinition?> judge, Func<TDefinition, string> name, string kind) where TDefinition : class
    {
        var all = new Dictionary<string, TDefinition>(StringComparer.Ordinal);
        foreach (var draft in drafts)
        {
            if (judge(draft) is not { } definition) continue;
            var label = $"{kind} {name(definition)}";
            if (definition is InformationField field)
            {
                if (!Names.IsField(field.Name)) _problems.Add($"{label}: the name must have 1 to 64 letters, digits, '_' or '-', starting with a letter.");
            }
            else
            {
                Name(label, name(definition));
            }

            Add(all, name(definition), definition, label);
        }

        return all;
    }

    private void Report(string label, List<string> problems) => _problems.AddRange(problems.Select(problem => $"{label}: {problem}"));

    private void Add<T>(Dictionary<string, T> all, string name, T definition, string label)
    {
        if (!all.TryAdd(name, definition)) _problems.Add($"{label} is registered more than once.");
    }

    private void Once<T>(IEnumerable<T> definitions, Func<T, Type> type, Func<T, string> label)
    {
        foreach (var group in definitions.GroupBy(type).Where(group => group.Count() > 1))
            _problems.Add($"The type {group.Key.Name} is registered as {string.Join(" and ", group.Select(label))}. Use one type for each.");
    }

    private void Unregistered(string section, IEnumerable<string> configured, IEnumerable<string> registered)
    {
        foreach (var name in configured.Except(registered, StringComparer.Ordinal))
            _problems.Add(string.Create(CultureInfo.InvariantCulture, $"Portaqor:{section}:{name} is configured but not registered."));
    }

    private static FrozenDictionary<string, T> Freeze<T>(Dictionary<string, T> all) => all.ToFrozenDictionary(StringComparer.Ordinal);

    [GeneratedRegex(@"\A\.[a-z0-9]{1,10}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Extension();
}
