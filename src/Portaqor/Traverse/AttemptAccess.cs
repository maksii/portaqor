using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Tether;
using Portaqor.Threshold;

namespace Portaqor.Traverse;

/// <summary>Whether a job may run now: before each attempt and again while it runs. Singleton.</summary>
/// <remarks>
/// A visitor or contact who passed a public rule at the start keeps the original row because a code or CAPTCHA answer works once.
/// A contact must still be active. A system or schedule always needs a fresh decision.
/// </remarks>
internal sealed class AttemptAccess(IAccessControl access, ITableCatalog tables, IDataverseConnection dataverse, EngineTimes times)
{
    /// <summary>The decision that starts an attempt.</summary>
    /// <remarks>
    /// <c>record</c>: The row that was stored when the job was started.<br/>
    /// <c>isStart</c>: The input becomes a new job, so <c>AllowStart</c> is asked too.
    /// </remarks>
    public async Task<Decision> DecideAsync(CallState call, JobDefinition job, object input, RowReference? record, bool fresh, CancellationToken cancellationToken, bool isStart = false)
    {
        // A converter or a changed registration may read another ID out of the same input. Nobody has checked that one.
        if (!job.MatchesTarget(record) || job.RecordId is { } id && record?.Id != id(input)) return Refused(job, "the input or registration no longer matches the original row");
        if (UsedPublicRule(call, job)) return await DecidePublicAsync(call, job, record, cancellationToken);
        var request = isStart ? AccessRequest.ForStart(call, job, input) : AccessRequest.For(call, job, input);
        return Same(job, record, await access.DecideAsync(request with { MaxAge = fresh ? TimeSpan.Zero : MaxAge(job) }, cancellationToken));
    }

    /// <summary>The same question for a job that runs. Its answer replaces the decision of the call.</summary>
    public async Task<Decision> DecideAgainAsync(CallState call, JobDefinition job, object input, RowReference? record, CancellationToken cancellationToken)
    {
        if (UsedPublicRule(call, job)) return await FindInactiveAsync(call, job, cancellationToken) ?? call.Decision!;
        if (!call.RecordDeleted)
            return Same(job, record, await access.DecideAsync(AccessRequest.For(call, job, input) with { MaxAge = MaxAge(job) }, cancellationToken));
        // A row that the job itself has deleted cannot be asked for any more. Everything that needs no row still is.
        var rule = WithoutRow(job.Data.Rule);
        return await (rule is null ? FindInactiveAsync(call, job, cancellationToken) : FindRefusalAsync(call, job, rule, cancellationToken)) ?? call.Decision!;
    }

    /// <summary>
    /// What a rule still asks when there is no row: the parts about the caller. Null when nothing is left to ask, also for a choice of which one side
    /// is about rows only, because nobody can tell that this side does not hold.
    /// </summary>
    private static Rule? WithoutRow(Rule rule)
    {
        switch (rule)
        {
            // These decide about rows: asked without one, or for a deleted one, they could only refuse.
            case BaselineRule or PathRule or CustomRule or MayCreateRule or WhereRule or WhereRowRule:
                return null;
            case AllRule all:
                Rule[] required = [.. all.Parts.Select(WithoutRow).OfType<Rule>()];
                return required.Length > 0 ? Rule.All(required) : null;
            case AnyRule any:
                var choices = any.Parts.Select(WithoutRow).ToList();
                return choices.All(choice => choice is not null) ? Rule.Any([.. choices.OfType<Rule>()]) : null;
            default:
                return rule;
        }
    }

    private static bool UsedPublicRule(CallState call, JobDefinition job) =>
        job.Public is not null && call.Originator.Kind is OriginatorKind.Contact or OriginatorKind.Visitor;

    private static Decision Refused(JobDefinition job, string reason) => Decision.Denied(new AuthorizationInfo(job.Data.Rule.ToString()!, []), $"{job.Label}: {reason}.");

    private static Decision Same(JobDefinition job, RowReference? record, Decision decision)
    {
        if (!decision.IsAllowed) return decision;
        if (!decision.AllowsJob()) return Decision.Denied(decision.Authorization, $"{job.Label}: the originator may not see any row.");
        // Either a rule that finds a row or a mutable handler input can name a different row at the next check.
        return job.Data.Target is TargetKind.Record or TargetKind.FoundRecord && (decision.Row is not { } row || record != new RowReference(row.Table, row.Id))
            ? Decision.Denied(decision.Authorization, $"{job.Label}: the rule finds another row than the job was started for.")
            : decision;
    }

    private TimeSpan MaxAge(JobDefinition job) => job.MaxDecisionAge < times.AccessAge ? job.MaxDecisionAge : times.AccessAge;

    private async Task<Decision> DecidePublicAsync(CallState call, JobDefinition job, RowReference? record, CancellationToken cancellationToken)
    {
        if (await FindInactiveAsync(call, job, cancellationToken) is { } inactive) return inactive;
        var authorization = new AuthorizationInfo(job.Data.Rule.ToString()!, []);
        switch (job.Data.Target)
        {
            case TargetKind.None:
                return Decision.Allowed(authorization);
            case TargetKind.Create:
                // Each new row is still checked on its own.
                return Decision.Allowed(authorization, new RowAccess.Application(RowPredicate.Everything));
            case TargetKind.List:
                // Which rows the rule had allowed is not known any more, so there are none.
                return Decision.Allowed(authorization, new RowAccess.Refused("A public rule runs only at the start, so its list is not known later."));
        }

        if (record is not { } known || known.Table != job.Data.Table) return Refused(job, "no row was stored for it");
        var table = await tables.FindAsync(call.Site.Environment, known.Table, cancellationToken) ?? throw new InvalidOperationException($"{job.Label}: the table {known.Table} does not exist.");
        var only = new RowAccess.Application(RowPredicate.Equal(table.PrimaryKey, known.Id));
        return await dataverse.FindAsync(call.ForCheck(), only, known.Table, known.Id, job.Data.Reads, cancellationToken) is { } row
            ? Decision.Allowed(authorization, only, row)
            : Refused(job, "its row does not exist any more");
    }

    /// <summary>The refusal for a contact who is not active any more, or null.</summary>
    private async Task<Decision?> FindInactiveAsync(CallState call, JobDefinition job, CancellationToken cancellationToken)
    {
        return call.Originator.Kind is OriginatorKind.Contact ? await FindRefusalAsync(call, job, Rule.SignedIn(), cancellationToken) : null;
    }

    /// <summary>The refusal by a rule about the caller alone, or null. A contact who is not active passes none.</summary>
    private async Task<Decision?> FindRefusalAsync(CallState call, JobDefinition job, Rule rule, CancellationToken cancellationToken)
    {
        var decision = await access.DecideAsync(
            new AccessRequest { Call = call, Rules = new DataRules { Label = job.Label, Rule = rule, Target = TargetKind.None }, MaxAge = MaxAge(job) }, cancellationToken);
        return decision.IsAllowed ? null : decision;
    }
}
