using Microsoft.Extensions.DependencyInjection;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.IntegrationTests.Storage;
using Portaqor.IntegrationTests.Traverse;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Portaqor.Traverse;
using Reference = Portaqor.TestKit.Reference;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>
/// Every kind of work on a row and on a job about it under every kind of rule, on every permission model: the entitled contact may, a stranger may
/// not. A new rule or model belongs in this table.
/// </summary>
/// <remarks>Public registrations take only custom rules (PublicTests), and the file operations are in the note tests.</remarks>
public sealed class RightsMatrixTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Path = "mine";

    private readonly Evaluator _evaluator = new();
    private readonly Dictionary<Guid, Guid> _owners = [];
    private AccessWorld _world = null!;
    private LabDatabase _database = null!;
    private FakeDataverse _d = null!;
    private Guid _ada, _ben, _cleo;

    private static readonly Dictionary<string, Rule> Kinds = new()
    {
        ["baseline"] = Rule.Baseline(),
        ["path"] = Rule.Path(Path),
        ["custom"] = Rule.Custom<Evaluator>(),
        ["advised"] = Rule.Advised<Evaluator>(Rule.Baseline()),
        ["signedIn"] = Rule.SignedIn(),
        ["roles"] = Rule.Roles("Agent"),
        ["allBaselinePath"] = Rule.All(Rule.Baseline(), Rule.Path(Path)),
        ["anyBaselinePath"] = Rule.Any(Rule.Baseline(), Rule.Path(Path)),
        ["allBaselineCustom"] = Rule.All(Rule.Baseline(), Rule.Custom<Evaluator>()),
        ["anyBaselineCustom"] = Rule.Any(Rule.Baseline(), Rule.Custom<Evaluator>()),
    };

    /// <summary>Site of each permission model.</summary>
    private static readonly string[] Sites = ["standard", "application", "portaluser"];

    public static TheoryData<string, string> Cells
    {
        get
        {
            var cells = new TheoryData<string, string>();
            foreach (var site in Sites)
            {
                foreach (var kind in Kinds.Keys) cells.Add(site, kind);
            }

            return cells;
        }
    }

    public async ValueTask InitializeAsync()
    {
        _database = new LabDatabase(await postgres.CreateDatabaseAsync("rights", Schema.MigrateAsync));
        _world = await AccessWorld.StartAsync(
            p =>
            {
                foreach (var (name, rule) in Kinds)
                {
                    var key = name.ToLowerInvariant();
                    p.Scope(key).OnRecord("smp_case").Allow(rule).OnSites(Sites);
                    p.Job<RowInput, Answer>(key).OnRecord("smp_case", input => input.Id, Privilege.Write).Allow(rule).Watch(rule).Cancel(rule).Input<Note>("go", rule).OnSites(Sites)
                        .Handle((_, _, _) => Task.FromResult(new Answer("")));
                    // Without rules of its own a job is its owner's, who has to pass the start rule still.
                    p.Job<RowInput, Answer>($"own-{key}").OnRecord("smp_case", input => input.Id, Privilege.Write).Allow(rule).Input<Note>("go").OnSites(Sites)
                        .Handle((_, _, _) => Task.FromResult(new Answer("")));
                }
            },
            [
                new PortalPlan("standard"),
                new PortalPlan("application", DataModel.Enhanced, "Enhanced", ActAs: "Application"),
                new PortalPlan("portaluser", DataModel.Enhanced, "Enhanced", ActAs: "PortalUser"),
            ],
            PathTests.Settings(Path, "read write create delete append appendTo", "smp_case via smp_contactid"),
            services: services => services.AddSingleton(_evaluator).AddSingleton<IDatabase>(_database));
        _d = _world.Dataverse;
        _ada = _d.Add("contact", new { firstname = "Ada" });
        _ben = _d.Add("contact", new { firstname = "Ben" });
        _cleo = _d.Add("contact", new { firstname = "Cleo" });
        foreach (var name in Sites)
        {
            var site = _world.Sites[name];
            var role = site.Role("Agent");
            site.Permission("own", "smp_case", Scope.Contact, Rights.All, [role], "smp_contact_smp_case");
            site.Permission("me", "contact", Scope.Self, Rights.All, [role]);
            site.Assign(_ada, role);
            site.Assign(_ben, role);
            if (name == "standard") continue;
            foreach (var contact in new[] { _ada, _ben, _cleo }) site.MapUser(contact);
        }

        // The evaluator of the consumer: a contact has the rows that are his.
        _evaluator.Answer = (question, _) =>
        {
            if (question.Advice is not null) return Task.FromResult(AccessAnswer.FollowRule());
            var contact = question.Originator.ContactId;
            var own = _owners.Where(row => row.Value == contact).Select(row => row.Key).ToArray();
            var created = question.Changes?.GetValueOrDefault("smp_contactid") is RowReference owner;
            return Task.FromResult(
                question.RecordId is { } id ? own.Contains(id) ? AccessAnswer.Allow() : AccessAnswer.Deny("not yours")
                : question.Changes is not null ? created && ((RowReference)question.Changes["smp_contactid"]!).Id == contact ? AccessAnswer.Allow() : AccessAnswer.Deny("not for you")
                // Before the values of a new row are known, the question is only whether this caller creates at all.
                : question.Privilege.HasFlag(Privilege.Create) ? AccessAnswer.Allow()
                : AccessAnswer.AllowOnly(own));
        };
    }

    public async ValueTask DisposeAsync()
    {
        await _world.DisposeAsync();
        await _database.DisposeAsync();
    }

    private Guid Case(Guid owner)
    {
        var id = _d.Add("smp_case", new { smp_title = "case", smp_contactid = owner });
        _owners[id] = owner;
        return id;
    }

    /// <summary>A new kind of rule, permission model or way to act has no row in the table yet.</summary>
    [Fact]
    public void Every_kind_of_rule_and_of_site_is_in_the_table()
    {
        // Systems: RuleTests. Owner: only for jobs, asked in the jobs without rules of their own.
        Rule[] elsewhere = [Rule.Systems(), Rule.Owner()];
        Assert.Equal(
            typeof(Rule).Assembly.GetTypes().Where(type => type.IsSubclassOf(typeof(Rule))).Select(type => type.Name).Order(),
            Kinds.Values.Concat(elsewhere).Select(rule => rule.GetType().Name).Distinct().Order());
        Assert.Equal(["Standard", "Enhanced"], Enum.GetNames<PermissionModel>());
        Assert.Equal(["Application", "PortalUser"], Enum.GetNames<ActAs>());
    }

    [Theory]
    [MemberData(nameof(Cells))]
    public async Task The_entitled_contact_may_and_a_stranger_may_not(string site, string kind)
    {
        var rule = Kinds[kind];
        // Who has no right: the other contact where the rule is about rows, else who the rule does not name.
        Guid? stranger = kind switch { "signedIn" => null, "roles" => _cleo, _ => _ben };
        var aboutRows = stranger == _ben;
        var (mine, second, third, theirs) = (Case(_ada), Case(_ada), Case(_ada), Case(_ben));
        var failures = new List<string>();
        void Expect(string cell, bool expected, bool actual)
        {
            if (expected != actual) failures.Add($"{cell}: {(expected ? "refused" : "allowed")}");
        }

        var link = Ask.Link("smp_case_case", "smp_case", rule);
        var parent = Ask.Link("smp_parentcaseid", "smp_case", rule);
        var change = Ask.Rules(rule, Privilege.Write, writes: ["smp_title"], lookups: [parent]);
        var linking = Ask.Rules(rule, Privilege.Write, links: [link]);
        var delete = Ask.Rules(rule, Privilege.Delete, deletesChildRows: true);
        var create = Ask.Rules(rule, Privilege.Create, target: TargetKind.Create, writes: ["smp_title"], lookups: [Ask.Link("smp_contactid", "contact", Rule.SignedIn())], changesAccess: ["smp_contactid"]);

        Expect("read", true, await _world.MayAsync(Privilege.Read, _ada, mine, rule, site: site));
        Expect("read of a stranger", false, await Allowed(Privilege.Read));
        var listed = await _world.ListAsync(_ada, rule, site: site);
        Expect("list", true, listed?.Contains(mine) == true);
        var others = stranger is null ? await _world.ListAsync(null, rule, site: site) : await _world.ListAsync(stranger, rule, site: site);
        Expect("list of a stranger", false, others?.Contains(mine) == true);

        var scope = _world.Get<Registrations>().Scopes[kind.ToLowerInvariant()];
        async Task<ScopeAnswer> Topic(Guid? contact) => (await _world.Access.DecideScopesAsync(
            _world.Call(null, contact, null, site, CallKind.Stream), [(scope, new ScopeKey(mine.ToString("D")))], TimeSpan.Zero, AccessWorld.Token))[0];
        Expect("topic", true, await Topic(_ada) is ScopeAnswer.Allowed);
        Expect("topic of a stranger", false, await Topic(stranger) is ScopeAnswer.Allowed);

        Expect("write", true, await _world.UpdateAsync(change, _ada, mine, new { smp_title = "changed" }, site) is null);
        Expect("lookup to an own row", true, await _world.UpdateAsync(change, _ada, mine, new { smp_parentcaseid = second }, site) is null);
        Expect("link", true, await _world.LinkAsync(linking, _ada, mine, "smp_case_case", second, site: site) is null);
        Expect("unlink", true, await _world.LinkAsync(linking, _ada, mine, "smp_case_case", second, unlink: true, site: site) is null);
        if (aboutRows)
        {
            Expect("lookup to a foreign row", false, await _world.UpdateAsync(change, _ada, mine, new { smp_parentcaseid = theirs }, site) is null);
            Expect("link to a foreign row", false, await _world.LinkAsync(linking, _ada, mine, "smp_case_case", theirs, site: site) is null);
            Expect("unlink of a foreign row", false, await _world.LinkAsync(linking, _ada, mine, "smp_case_case", theirs, unlink: true, site: site) is null);
        }

        var made = await _world.CreateAsync(create, _ada, new { smp_title = "new", smp_contactid = _ada }, site);
        Expect($"create ({made.Refusal?.Message})", true, made.Refusal is null);
        Expect("create by or for a stranger", false, (await _world.CreateAsync(create, stranger, new { smp_title = "new", smp_contactid = _ada }, site)).Refusal is null);

        if (stranger is { } other)
        {
            Expect("write of a stranger", false, await _world.UpdateAsync(change, other, mine, new { smp_title = "foreign" }, site) is null);
            Expect("link of a stranger", false, await _world.LinkAsync(linking, other, mine, "smp_case_case", second, site: site) is null);
            Expect("delete of a stranger", false, await _world.DeleteAsync(delete, other, third, site) is null);
        }

        Expect("delete", true, await _world.DeleteAsync(delete, _ada, third, site) is null);

        var key = kind.ToLowerInvariant();
        var job = await StartAsync(key, mine);
        var owned = await StartAsync($"own-{key}", mine);
        foreach (var action in Enum.GetValues<JobAction>())
        {
            Expect($"{action} of a job", true, await MayUseAsync(job, action, _ada));
            Expect($"{action} of a job by a stranger", false, await MayUseAsync(job, action, stranger));
            Expect($"{action} of an own job", true, await MayUseAsync(owned, action, _ada));
            // Also a contact whom the start rule accepts does not own the job of another one.
            Expect($"{action} of the job of somebody else", false, await MayUseAsync(owned, action, stranger ?? _cleo));
        }

        if (aboutRows)
        {
            // The one who started a job about a row that is not, or no longer, hers sees nothing of it.
            var foreign = await StartAsync(key, theirs);
            var ownedForeign = await StartAsync($"own-{key}", theirs);
            foreach (var action in Enum.GetValues<JobAction>())
            {
                Expect($"{action} of a job about a foreign row", false, await MayUseAsync(foreign, action, _ada));
                Expect($"{action} of an own job about a foreign row", false, await MayUseAsync(ownedForeign, action, _ada));
            }
        }

        if (rule is AllRule or AnyRule && rule.SelfAndParts().OfType<CustomRule>().Any())
        {
            // The two parts disagree: the permissions of the portal give the row, the evaluator does not.
            var split = Case(_ada);
            _owners[split] = _ben;
            var either = rule is AnyRule;
            Expect("read where one part says no", either, await _world.MayAsync(Privilege.Read, _ada, split, rule, site: site));
            Expect("list where one part says no", either, (await _world.ListAsync(_ada, rule, site: site))?.Contains(split) == true);
            Expect("write where one part says no", either, await _world.UpdateAsync(change, _ada, split, new { smp_title = "split" }, site) is null);
            Expect("watch where one part says no", either, await MayUseAsync(await StartAsync(key, split), JobAction.Watch, _ada));
        }

        Assert.Empty(failures);

        // Stored as the route stores it, without asking the rule.
        async Task<Guid> StartAsync(string type, Guid record)
        {
            var start = JobStart.For(_world.Call(null, _ada, null, site), _world.Get<Registrations>().Jobs[type], new RowInput(record));
            var work = _world.Get<WorkUnits>().Begin();
            _world.Get<IJobStarter>().Add(work, start);
            await work.CommitAsync(AccessWorld.Token);
            return start.Id;
        }

        async Task<bool> MayUseAsync(Guid id, JobAction action, Guid? contact)
        {
            try
            {
                await _world.Get<IJobAccess>().FindAsync(_world.Call(null, contact, null, site), id, action, action is JobAction.Input ? "go" : null, TimeSpan.Zero, AccessWorld.Token);
                return true;
            }
            catch (PortaqorException exception) when (exception.Code is ErrorCode.Denied)
            {
                return false;
            }
        }

        async Task<bool> Allowed(Privilege privilege) => (await _world.DecideAsync(Ask.Rules(rule, privilege), stranger, mine, site)).IsAllowed;
    }
}
