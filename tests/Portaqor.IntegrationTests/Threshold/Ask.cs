using System.Collections.Frozen;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>Questions to the access control without a registration for each one. It has the rules that a registration would have.</summary>
internal static class Ask
{
    public static DataRules Rules(
        Rule rule, Privilege named, string table = "smp_case", TargetKind target = TargetKind.Record, string[]? reads = null, string[]? writes = null, LinkRule[]? lookups = null, LinkRule[]? links = null,
        string[]? changesAccess = null, bool deletesChildRows = false, UnderRule? under = null) => new()
        {
            Label = "operation test",
            Rule = rule,
            Target = target,
            Table = table,
            Named = named,
            Reads = (reads ?? []).ToFrozenSet(),
            Writes = (writes ?? []).ToFrozenSet(),
            Lookups = lookups ?? [],
            Links = links ?? [],
            ChangesAccess = (changesAccess ?? []).ToFrozenSet(),
            DeletesChildRows = deletesChildRows,
            Under = under,
        };

    /// <summary>The question whether a contact may read one case, as <c>explain</c> asks it.</summary>
    public static AccessRequest Request(AccessWorld world, Guid contact, Guid id)
    {
        var rules = Rules(Rule.Baseline(), Privilege.Read);
        return new AccessRequest { Call = world.Call(null, contact, null), Rules = rules, RecordId = id, MaxAge = TimeSpan.Zero };
    }

    public static LinkRule Link(string name, string table, Rule rule, Func<object, Guid?>? id = null) => new(name, table, id, rule);

    public static async Task<Decision> DecideAsync(
        this AccessWorld world, DataRules rules, Guid? contact, Guid? id = null, string? site = null, object? input = null, TimeSpan? maxAge = null, Originator? originator = null, string? scopeKey = null)
    {
        var call = world.Call(null, contact, input, site, originator: originator);
        return await world.DecideAsync(rules, call, id, maxAge, scopeKey);
    }

    /// <summary>The call takes the decision over when it allows, as the pipeline does it.</summary>
    public static async Task<Decision> DecideAsync(this AccessWorld world, DataRules rules, CallState call, Guid? id = null, TimeSpan? maxAge = null, string? scopeKey = null)
    {
        var decision = await world.Access.DecideAsync(
            new AccessRequest { Call = call, Rules = rules, RecordId = id, Input = call.Input, ScopeKey = scopeKey, MaxAge = maxAge ?? TimeSpan.FromMinutes(1) }, AccessWorld.Token);
        if (decision.IsAllowed) call.Allow(decision);
        return decision;
    }

    public static async Task<bool> MayAsync(this AccessWorld world, Privilege privilege, Guid? contact, Guid id, Rule? rule = null, string table = "smp_case", string? site = null) =>
        (await world.DecideAsync(Rules(rule ?? Rule.Baseline(), privilege, table), contact, id, site)).IsAllowed;

    /// <summary>The rows of a list for a contact, or null when the list is refused.</summary>
    public static async Task<HashSet<Guid>?> ListAsync(this AccessWorld world, Guid? contact, Rule? rule = null, string table = "smp_case", string? site = null)
    {
        var rules = Rules(rule ?? Rule.Baseline(), Privilege.Read, table, TargetKind.List);
        var call = world.Call(null, contact, null, site);
        var decision = await world.DecideAsync(rules, call);
        if (!decision.IsAllowed) return null;
        var found = new HashSet<Guid>();
        var page = new PageRequest(Size: 500);
        while (true)
        {
            var rows = await world.Get<Portaqor.Tether.IDataverseConnection>().QueryAsync(call, decision.Access!, rules, FetchQuery.From(table), page, AccessWorld.Token);
            found.UnionWith(rows.Items.Select(row => row.Id));
            if (rows.NextToken is null) return found;
            page = page with { Token = rows.NextToken };
        }
    }

    /// <summary>Decides, checks an update and writes it. Null when all of it succeeded, else the refusal.</summary>
    public static async Task<PortaqorException?> UpdateAsync(this AccessWorld world, DataRules rules, Guid contact, Guid id, object values, string? site = null, object? input = null)
    {
        var call = world.Call(null, contact, input, site);
        var decision = await world.DecideAsync(rules, call, id);
        if (!decision.IsAllowed) return new PortaqorException(ErrorCode.Denied, decision.Reason!);
        return await RefusalAsync(async () => await world.Get<Portaqor.Tether.IDataverseConnection>().UpdateAsync(
            call, await world.Access.CheckUpdateAsync(call, rules, call.Row!, RowValues.From(values), AccessWorld.Token), AccessWorld.Token));
    }

    /// <summary>Decides, checks a new row and creates it.</summary>
    public static async Task<(Guid? Id, PortaqorException? Refusal)> CreateAsync(this AccessWorld world, DataRules rules, Guid? contact, object values, string? site = null, object? input = null)
    {
        var call = world.Call(null, contact, input, site);
        var decision = await world.DecideAsync(rules, call);
        if (!decision.IsAllowed) return (null, new PortaqorException(ErrorCode.Denied, decision.Reason!));
        CreateAnswer answer = default!;
        if (await RefusalAsync(async () => answer = Assert.Single(await world.Access.CheckCreatesAsync(call, rules, [RowValues.From(values)], AccessWorld.Token))) is { } whole) return (null, whole);
        if (answer.Create is not { } create) return (null, answer.Refusal);
        var refusal = await RefusalAsync(() => world.Get<Portaqor.Tether.IDataverseConnection>().CreateAsync(call, create, AccessWorld.Token));
        return refusal is null ? (create.Id, null) : (null, refusal);
    }

    public static async Task<PortaqorException?> DeleteAsync(this AccessWorld world, DataRules rules, Guid contact, Guid id, string? site = null)
    {
        var call = world.Call(null, contact, null, site);
        var decision = await world.DecideAsync(rules, call, id);
        if (!decision.IsAllowed) return new PortaqorException(ErrorCode.Denied, decision.Reason!);
        return await RefusalAsync(async () => await world.Get<Portaqor.Tether.IDataverseConnection>().DeleteAsync(call, await world.Access.CheckDeleteAsync(call, rules, call.Row!, AccessWorld.Token), AccessWorld.Token));
    }

    public static async Task<PortaqorException?> LinkAsync(this AccessWorld world, DataRules rules, Guid contact, Guid id, string relationship, Guid other, bool unlink = false, string? site = null, object? input = null)
    {
        var call = world.Call(null, contact, input, site);
        var decision = await world.DecideAsync(rules, call, id);
        if (!decision.IsAllowed) return new PortaqorException(ErrorCode.Denied, decision.Reason!);
        return await RefusalAsync(async () =>
        {
            var link = await world.Access.CheckLinkAsync(call, rules, call.Row!, relationship, other, AccessWorld.Token);
            var dataverse = world.Get<Portaqor.Tether.IDataverseConnection>();
            await (unlink ? dataverse.UnlinkAsync(call, link, AccessWorld.Token) : dataverse.LinkAsync(call, link, AccessWorld.Token));
        });
    }

    private static async Task<PortaqorException?> RefusalAsync(Func<Task> run)
    {
        try
        {
            await run();
            return null;
        }
        catch (PortaqorException refusal)
        {
            return refusal;
        }
    }
}

/// <summary>The input of operations in these tests.</summary>
internal sealed record CaseInput(Guid CaseId, Guid? AccountId = null, Guid? OtherId = null);
