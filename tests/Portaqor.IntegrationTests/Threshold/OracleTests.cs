using System.Collections.Concurrent;
using CsCheck;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.TestKit;
using Portaqor.Tether;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>
/// Thousands of generated portals: what Portaqor allows is compared with the oracle of the test kit, which reads the documented rules in another way. A
/// failing example is made smaller by CsCheck, and its seed is in the message.
/// </summary>
public sealed class OracleTests
{
    private const int Threads = 4;

    private static readonly Privilege[] Each = [Privilege.Read, Privilege.Create, Privilege.Write, Privilege.Delete, Privilege.Append, Privilege.AppendTo];

    [Theory]
    [InlineData(DataModel.Standard)]
    [InlineData(DataModel.Enhanced)]
    public async Task Roles_parents_and_the_choice_to_narrow_children_stay_within_their_site(DataModel data)
    {
        await using var world = await AccessWorld.StartAsync(
            portals: [new PortalPlan("default", data), new PortalPlan("strict", data)],
            settings: new() { ["Portaqor:Sites:strict:RequireChildPermissionRoles"] = "true" });
        var ordinary = world.Sites["default"];
        var strict = world.Sites["strict"];
        var contact = world.Dataverse.Add("contact", new { firstname = "Ada" });
        var own = world.Dataverse.Add("smp_case", new { smp_contactid = contact });
        var task = world.Dataverse.Add("smp_task", new { smp_caseid = own });
        var member = ordinary.Role("Member");
        var senior = ordinary.Role("Senior");
        var strictMember = strict.Role("Member");
        var strictSenior = strict.Role("Senior");
        ordinary.Assign(contact, senior);
        strict.Assign(contact, strictSenior);
        var root = ordinary.Permission("cases", "smp_case", Scope.Contact, Rights.Read, [member, senior], "smp_contact_smp_case");
        var strictRoot = strict.Permission("cases", "smp_case", Scope.Contact, Rights.Read, [strictMember, strictSenior], "smp_contact_smp_case");
        ordinary.Permission("tasks", "smp_task", Scope.Parent, Rights.Read, [member], "smp_case_smp_task", root);
        strict.Permission("tasks", "smp_task", Scope.Parent, Rights.Read, [strictMember], "smp_case_smp_task", strictRoot);

        // A permission from the other site and a local permission naming a foreign role both fail, even though the contact has that role there.
        ordinary.Permission("foreign parent", "smp_task", Scope.Parent, Rights.Write, [senior], "smp_case_smp_task", strictRoot);
        var foreignRole = ordinary.Permission("foreign role", "smp_case", Scope.Contact, Rights.Read, [strictSenior], "smp_contact_smp_case");
        ordinary.Permission("foreign role tasks", "smp_task", Scope.Parent, Rights.Delete, [senior], "smp_case_smp_task", foreignRole);

        Assert.True(ordinary.Allows(contact, Rights.Read, "smp_task", task));
        Assert.False(ordinary.Allows(contact, Rights.Write, "smp_task", task));
        Assert.False(ordinary.Allows(contact, Rights.Delete, "smp_task", task));
        Assert.True(await world.MayAsync(Privilege.Read, contact, own, site: "strict"));
        Assert.False(await world.MayAsync(Privilege.Read, contact, task, table: "smp_task", site: "strict"));
        foreach (var privilege in Each)
        {
            var expected = ordinary.Allows(contact, (Rights)(int)privilege, "smp_task", task);
            Assert.Equal(expected, await world.MayAsync(privilege, contact, task, table: "smp_task", site: "default"));
        }
        Assert.False(await world.MayAsync(Privilege.Read, contact, task, table: "smp_task", site: "strict"));
    }

    /// <summary>On sites with the standard permission model the answers are equal, for each privilege, as a list and for one row.</summary>
    [Fact]
    public async Task A_standard_site_allows_exactly_what_the_table_permissions_say()
    {
        await using var worlds = await Worlds.StartAsync([new PortalPlan("classic"), new PortalPlan("modern", DataModel.Enhanced)]);
        await RunAsync(fixedModels: 10_000, randomModels: 500, async (model, seed) =>
        {
            var world = await worlds.TakeAsync();
            var site = world.Sites.ElementAt((int)(seed % 2));
            var rows = model.Write(world.Dataverse, site.Value, hasMappedUsers: false);
            try
            {
                await CompareAsync(world, site.Key, site.Value, rows, new Random((int)(seed % int.MaxValue)));
            }
            finally
            {
                rows.Delete(world.Dataverse, site.Value);
                world.Get<AccessFacts>().ClearAll();
                worlds.Return(world);
            }
        });
    }

    /// <summary>
    /// With enhanced authorization a row needs the table permissions and the record filters that the portal generated. The filters are evaluated a second
    /// time by the query engine of the fake Dataverse, and the permissions by the oracle. Then the portal falls behind: the records change and some
    /// privileges are lost: then the answer is never more than both allow. It can be less, because Dataverse also applies the rights of the contact's
    /// user to the rows that the query of the table permissions joins.
    /// </summary>
    [Fact]
    public async Task An_enhanced_site_allows_rows_where_the_permissions_and_the_generated_filters_both_do()
    {
        await using var worlds = await Worlds.StartAsync([new PortalPlan("enhanced", DataModel.Enhanced, "Enhanced")]);
        var (some, narrowed) = (0, 0);
        await RunAsync(fixedModels: 1000, randomModels: 250, async (model, seed) =>
        {
            var world = await worlds.TakeAsync();
            var (site, d) = (world.Site, world.Dataverse);
            var rows = model.Write(d, site, hasMappedUsers: true);
            var random = new Random((int)(seed % int.MaxValue));
            try
            {
                for (var round = 0; round < 2; round++)
                {
                    foreach (var contact in rows.Contacts)
                    {
                        var table = PortalModel.Tables[random.Next(PortalModel.Tables.Length)];
                        var user = d.Rows("powerpagesusermapping").Where(row => row.LookupId("contact") == contact).Select(row => row.LookupId("systemuser")).Single()!.Value;
                        // What Dataverse gives the user by the stored filters. A filter that the portal left without a condition gives every row, and the table
                        // permissions narrow it.
                        IReadOnlySet<Guid> Stored(Rights right) => site.SelectedByStoredFilters(user, right, table);
                        var permitted = site.Allowed(contact, Rights.Read, table);
                        var expected = permitted.Intersect(Stored(Rights.Read)).ToHashSet();
                        var listed = await ListOrNothingAsync(world, contact, table);
                        if (round == 0) Same(expected, listed, $"Round {round}: Read on {table} for {contact}");
                        else Assert.True(listed.IsSubsetOf(expected), $"Round {round}: Read on {table} for {contact}: too many {string.Join(", ", listed.Except(expected))}");
                        if (expected.Count > 0) Interlocked.Increment(ref some);
                        if (expected.Count < permitted.Count) Interlocked.Increment(ref narrowed);
                        foreach (var privilege in Each)
                        {
                            var all = d.Rows(table);
                            var id = all[random.Next(all.Count)].Id;
                            var decision = await RecordAsync(world, "enhanced", contact, table, id, privilege);
                            // The user of the contact reads the row and has the named privilege for it, by the generated filters.
                            var right = Enum.Parse<Rights>(privilege.ToString());
                            // Where the application asks, a question about one of the two append privileges asks the filters of both, as a link does.
                            Rights[] filters = right is Rights.Append or Rights.AppendTo ? [Rights.Read, Rights.Append, Rights.AppendTo] : [Rights.Read, right];
                            // A new note is also appended to its record, so it is asked for both append rights.
                            if (table == "annotation" && privilege is Privilege.Create) filters = [Rights.Read, Rights.Create, Rights.Append, Rights.AppendTo];
                            var allowed = site.Allowed(contact, right, table).Contains(id)
                                // A new note also needs Append To on itself, as the portal was seen to ask.
                                && (table != "annotation" || privilege is not Privilege.Create || site.Allowed(contact, Rights.AppendTo, table).Contains(id)) && filters.All(needed => Stored(needed).Contains(id))
                                && (privilege is not (Privilege.Write or Privilege.Create) || site.Allowed(contact, Rights.Read, table).Contains(id));
                            Assert.True(decision.IsAllowed == allowed || (round > 0 && allowed), $"Round {round}: {privilege} on {table} {id} for {contact}: {decision.IsAllowed} {decision.Reason}");
                        }
                    }

                    if (round > 0) break;
                    Lag(site, d, rows, random);
                    world.Get<AccessFacts>().ClearAll();
                }
            }
            finally
            {
                site.Lagging = false;
                rows.Delete(d, site);
                world.Get<AccessFacts>().ClearAll();
                worlds.Return(world);
            }
        });
        // The comparison would prove nothing if nobody saw anything, or if the portal never differed from the permissions.
        Assert.True(some > 200 && narrowed > 20, $"{some} lists with rows, {narrowed} narrower than the permissions");
    }

    /// <summary>A list that Dataverse refuses the user of the contact, who lacks the privilege, has no row.</summary>
    private static async Task<HashSet<Guid>> ListOrNothingAsync(AccessWorld world, Guid contact, string table)
    {
        try
        {
            return await world.ListAsync(contact, table: table) ?? [];
        }
        catch (PortaqorException refusal) when (refusal.Code is ErrorCode.Denied)
        {
            return [];
        }
    }

    /// <summary>The portal stops generating: some web roles lose a privilege, and the records change.</summary>
    private static void Lag(PowerPagesSite site, FakeDataverse d, PortalRows rows, Random random)
    {
        site.Lagging = true;
        var webRoles = d.Rows("powerpagecomponent").Where(row => row["powerpagecomponenttype"] is 11).Select(row => row.Id).ToList();
        foreach (var (webRole, table) in webRoles.SelectMany(webRole => PortalModel.Tables.Select(table => (webRole, table))).Where(_ => random.Next(2) == 0).ToList())
            site.SetPrivilege(webRole, Rights.Read, table, null);
        foreach (var permission in d.Rows("powerpagecomponent").Where(row => row["powerpagecomponenttype"] is 18 && random.Next(4) == 0).Select(row => row.Id).ToList()) site.SetActive(permission, false);
        var accounts = d.Rows("account");
        foreach (var contact in rows.Contacts.Where(_ => random.Next(2) == 0))
            d.Update("contact", contact, new { parentcustomerid = accounts.Count == 0 ? (Portaqor.Testing.Reference?)null : new Portaqor.Testing.Reference("account", accounts[random.Next(accounts.Count)].Id) });
    }

    /// <summary>
    /// Notes that a consumer's own operation creates, with random rows and permissions: the record is named by Under or by a lookup. Whatever Portaqor
    /// accepts, the oracle allows: the note for Create and Append To and its record for Append, and with enhanced authorization both append rights on both.
    /// </summary>
    [Fact]
    public async Task No_accepted_note_of_an_operation_is_outside_the_rights()
    {
        var (fixedModels, randomModels) = (600, 200);
        await using var worlds = await Worlds.StartAsync([new PortalPlan("classic"), new PortalPlan("modern", DataModel.Enhanced), new PortalPlan("enhanced", DataModel.Enhanced, "Enhanced")]);
        var (accepted, refused, tooMany) = (0, 0, 0);
        await RunAsync(fixedModels, randomModels, async (model, seed) =>
        {
            // Mostly everybody has the roles and the permissions have the rights, about notes and cases, and here and there one append right is missing.
            if (seed % 5 > 0)
            {
                model = model with
                {
                    Permissions = [.. model.Permissions.Select((permission, i) => permission with
                    {
                        Rights = (permission.Rights | (int)(Rights.Read | Rights.Create | Rights.Write | Rights.Append | Rights.AppendTo)) & ~(int)((seed + i) % 4 == 0 ? Rights.Append : (seed + i) % 4 == 1 ? Rights.AppendTo : Rights.None),
                        Table = i % 3 == 0 ? 4 : i % 3 == 1 ? 2 : permission.Table,
                        // Mostly a relationship that fits, and more often Global.
                        Relationship = 2 + permission.Relationship,
                        Scope = permission.Scope is Scope.Self || (seed + i) % 5 == 0 ? Scope.Global : permission.Scope,
                    })],
                    People = [.. model.People.Select(person => person with { Roles = 15 })],
                };
            }

            var world = await worlds.TakeAsync();
            var (name, site) = world.Sites.ElementAt((int)(seed % world.Sites.Count));
            var d = world.Dataverse;
            var rows = model.Write(d, site, hasMappedUsers: name == "enhanced");
            var random = new Random((int)(seed % int.MaxValue));
            try
            {
                foreach (var contact in rows.Contacts)
                {
                    for (var i = 0; i < 6; i++)
                    {
                        var table = random.Next(3) == 0 ? (random.Next(2) == 0 ? "account" : "contact") : "smp_case";
                        var about = d.Rows(table)[random.Next(d.Rows(table).Count)].Id;
                        // Asked before the note is there, because a permission can also lead from a note to its record.
                        var both = name == "enhanced";
                        var record = site.Allows(contact, Rights.Append, table, about) && (!both || site.Allows(contact, Rights.AppendTo, table, about));
                        // The oracle looks at rows that exist, so the note is there for the question.
                        var probe = d.Add("annotation", new { subject = "note", objectid = new Portaqor.Testing.Reference(table, about) });
                        var allowed = record && site.Allows(contact, Rights.Create, "annotation", probe) && site.Allows(contact, Rights.AppendTo, "annotation", probe)
                            && (!both || site.Allows(contact, Rights.Append, "annotation", probe));
                        d.Delete("annotation", probe);
                        var byUnder = i % 2 == 0;
                        var rules = byUnder
                            ? Ask.Rules(Rule.Baseline(), Privilege.Create, "annotation", TargetKind.Create, writes: ["subject"], under: new UnderRule("objectid", table, input => ((CaseInput)input).CaseId))
                            : Ask.Rules(Rule.Baseline(), Privilege.Create, "annotation", TargetKind.Create, writes: ["subject"], lookups: [Ask.Link("objectid", table, Rule.Baseline())], changesAccess: ["objectid"]);
                        object values = byUnder ? new { subject = "note" } : new { subject = "note", objectid = new RowReference(table, about) };
                        var (id, refusal) = await world.CreateAsync(rules, contact, values, name, byUnder ? new CaseInput(about) : null);
                        Assert.True(refusal is null || refusal.Code is ErrorCode.Denied, refusal?.ToString());
                        Assert.True(refusal is not null || allowed, $"{contact} on {name} created a note on {table} {about} by {(byUnder ? "Under" : "a lookup")}, which the oracle refuses");
                        if (id is { } made) d.Delete("annotation", made);
                        if (refusal is null) Interlocked.Increment(ref accepted);
                        else Interlocked.Increment(ref refused);
                        if (refusal is not null && allowed) Interlocked.Increment(ref tooMany);
                    }
                }
            }
            finally
            {
                rows.Delete(d, site);
                world.Get<AccessFacts>().ClearAll();
                worlds.Return(world);
            }
        });
        TestContext.Current.TestOutputHelper!.WriteLine($"{accepted} notes accepted, {refused} refused, {tooMany} of them although the oracle would allow them.");
        // The comparison would prove nothing if every note were refused.
        Assert.True(accepted > fixedModels / 2, $"Only {accepted} notes were accepted, {refused} refused.");
        Assert.True(tooMany < accepted / 4, $"{tooMany} notes were refused although they are allowed, and {accepted} accepted.");
    }

    /// <summary>
    /// Random changes of lookups. A change that Portaqor accepts must be allowed by the oracle before and after it, or somebody has moved a row out of
    /// his rights or into them. The other way round Portaqor may refuse more, because it looks at the row before it is written.
    /// </summary>
    [Fact]
    public async Task No_accepted_change_of_a_lookup_starts_or_ends_outside_the_rights()
    {
        var (fixedModels, randomModels) = (1000, 300);
        await using var worlds = await Worlds.StartAsync([new PortalPlan("classic"), new PortalPlan("modern", DataModel.Enhanced)]);
        var (accepted, refused, tooMany) = (0, 0, 0);
        await RunAsync(fixedModels, randomModels, async (model, seed) =>
        {
            // Mostly everybody has the rights and the roles, so that the scopes and chains decide, and half of the permissions are about cases.
            if (seed % 5 > 0)
            {
                model = model with
                {
                    Permissions = [.. model.Permissions.Select(permission => permission with { Rights = permission.Rights | (int)(Rights.Read | Rights.Write | Rights.AppendTo), Table = permission.Table > 3 ? 2 : permission.Table })],
                    People = [.. model.People.Select(person => person with { Roles = 15 })],
                };
            }

            var world = await worlds.TakeAsync();
            var (name, site) = world.Sites.ElementAt((int)(seed % world.Sites.Count));
            var rows = model.Write(world.Dataverse, site, hasMappedUsers: false);
            var random = new Random((int)(seed % int.MaxValue));
            try
            {
                foreach (var contact in rows.Contacts)
                {
                    for (var i = 0; i < 6; i++)
                    {
                        var outcome = await ChangeAsync(world, name, site, contact, random);
                        if (outcome is true) Interlocked.Increment(ref accepted);
                        else if (outcome is false) Interlocked.Increment(ref refused);
                        else Interlocked.Increment(ref tooMany);
                    }
                }
            }
            finally
            {
                rows.Delete(world.Dataverse, site);
                world.Get<AccessFacts>().ClearAll();
                worlds.Return(world);
            }
        });
        TestContext.Current.TestOutputHelper!.WriteLine($"{accepted} changes accepted, {refused} refused as the oracle says, {tooMany} refused although it would allow them.");
        // The comparison would prove nothing if every change were refused.
        Assert.True(accepted > (fixedModels + randomModels) / 4, $"Only {accepted} changes were accepted.");
        Assert.True(tooMany < accepted / 4, $"{tooMany} changes were refused although they are allowed, and {accepted} accepted.");
    }

    private static readonly (string Table, string Column, string Target)[] Changes =
    [
        ("smp_case", "smp_accountid", "account"), ("smp_case", "smp_contactid", "contact"), ("smp_case", "smp_parentcaseid", "smp_case"), ("smp_case", "smp_customerid", "account"),
        ("smp_case", "smp_customerid", "contact"), ("smp_task", "smp_caseid", "smp_case"), ("smp_task", "smp_contactid", "contact"), ("account", "parentaccountid", "account"),
        ("account", "primarycontactid", "contact"),
        ("annotation", "objectid", "smp_case"), ("annotation", "objectid", "account"), ("annotation", "objectid", "contact"),
    ];

    /// <returns>True for an accepted change, false for a refused one, null for one that the oracle would have allowed.</returns>
    private static async Task<bool?> ChangeAsync(AccessWorld world, string name, PowerPagesSite site, Guid contact, Random random)
    {
        var d = world.Dataverse;
        var (table, column, target) = Changes[random.Next(Changes.Length)];
        var row = d.Rows(table)[random.Next(d.Rows(table).Count)];
        RowReference? value = random.Next(4) == 0 ? null : new RowReference(target, d.Rows(target)[random.Next(d.Rows(target).Count)].Id);
        var others = Changes.Where(change => change.Table == table && change.Column == column).Select(change => Ask.Link(column, change.Target, Rule.SignedIn())).ToArray();
        // The rule for the linked rows is open here, because this test is about the changed row. Its own privileges are Write and Append To.
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Write, table, lookups: others, changesAccess: [column]);
        var before = site.Allows(contact, Rights.Write, table, row.Id) && site.Allows(contact, Rights.AppendTo, table, row.Id);
        var old = row[column];
        var accepted = await world.UpdateAsync(rules, contact, row.Id, new Dictionary<string, object?> { [column] = value }, name) is null;
        if (!accepted) d.Update(table, row.Id, new Dictionary<string, object?> { [column] = value is { } to ? new Portaqor.Testing.Reference(to.Table, to.Id) : null });
        var after = site.Allows(contact, Rights.Write, table, row.Id) && site.Allows(contact, Rights.AppendTo, table, row.Id);
        d.Update(table, row.Id, new Dictionary<string, object?> { [column] = old });
        Assert.True(!accepted || (before && after), $"{contact} changed '{column}' of {table} {row.Id} to {value}: allowed before {before}, after {after}");
        return accepted ? true : before && after ? null : false;
    }

    private static async Task CompareAsync(AccessWorld world, string name, PowerPagesSite site, PortalRows rows, Random random)
    {
        var d = world.Dataverse;
        foreach (var contact in rows.Contacts)
        {
            var caller = await world.Get<CallerReader>().ReadAsync(world.Call(null, contact, null, name).ForCheck(), TimeSpan.FromMinutes(1), AccessWorld.Token);
            foreach (var table in PortalModel.Tables)
            {
                foreach (var privilege in Each)
                {
                    // A third of the questions, and more portals instead.
                    if (random.Next(3) > 0) continue;
                    var expected = site.Allowed(contact, (Rights)(int)privilege, table);
                    var question = new RuleQuestion { Caller = caller, Rule = Rule.Baseline(), Kind = TargetKind.List, Table = table, Privileges = privilege };
                    var answer = await world.Get<RuleReader>().AskAsync(question, AccessWorld.Token);
                    var label = $"{privilege} on {table} for {contact}";
                    // The predicate itself, read in this process.
                    Same(expected, MemoryRows.Matching(d, table, answer.Where), label);
                    if (random.Next(15) > 0) continue;

                    // The same as FetchXML, for a list and for one row, together with the rest of a decision.
                    if (answer.Where is not (RowPredicate.NoRow or RowPredicate.EveryRow))
                    {
                        var (access, refusal) = await world.Get<RowAccessMaker>().MakeAsync(caller, table, RowWay.Application(answer.Where), 0, 0, AccessWorld.Token);
                        Assert.Null(refusal);
                        var found = access is RowAccess.Application { Where: var where } ? await world.Get<Portaqor.Tether.IApplicationConnection>().FindIdsAsync(world.Environment(), table, where, 900, DataversePurpose.Pages, AccessWorld.Token) : [];
                        Same(expected, [.. found!], $"{label} as a list");
                    }

                    if (d.Rows(table) is not { Count: > 0 } all) continue;
                    var id = all[random.Next(all.Count)].Id;
                    var decision = await RecordAsync(world, name, contact, table, id, privilege);
                    Assert.True(decision.IsAllowed == expected.Contains(id), $"{label}, row {id}: {decision.IsAllowed} {decision.Reason}");
                }
            }
        }
    }

    internal static Task<Decision> RecordAsync(AccessWorld world, string site, Guid contact, string table, Guid id, Privilege privilege, Rule? rule = null) => world.Access.DecideAsync(
        new AccessRequest
        {
            Call = world.Call(null, contact, null, site),
            Rules = new DataRules { Label = "test", Rule = rule ?? Rule.Baseline(), Target = TargetKind.Record, Table = table, Named = privilege },
            RecordId = id,
            MaxAge = TimeSpan.FromMinutes(1),
        },
        AccessWorld.Token);

    private static void Same(IReadOnlySet<Guid> expected, HashSet<Guid> actual, string label) =>
        Assert.True(actual.SetEquals(expected), $"{label}: too many {string.Join(", ", actual.Except(expected))}; missing {string.Join(", ", expected.Except(actual))}");

    /// <summary>The fixed models are the same in every run. The others are new each time, and CsCheck prints the seed of one that fails.</summary>
    private static async Task RunAsync(int fixedModels, int randomModels, Func<PortalModel, uint, Task> compare)
    {
        await Parallel.ForAsync(0, fixedModels, new ParallelOptions { MaxDegreeOfParallelism = Threads, CancellationToken = AccessWorld.Token }, async (i, _) =>
        {
            var model = PortalModel.Generator.Generate(new PCG((uint)i, 20261222), null, out var _);
            try
            {
                await compare(model, (uint)i);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"Fixed model {i}: {exception.Message}\n{Print(model)}", exception);
            }
        });
        // What is asked of a model follows from the model, so that the printed seed repeats the whole failure.
        await PortalModel.Generator.SampleAsync(model => compare(model, Print(model).Aggregate(2166136261u, (hash, letter) => (hash ^ letter) * 16777619u)), TestContext.Current.TestOutputHelper!.WriteLine, iter: randomModels, threads: Threads, print: Print);
    }

    private static string Print(PortalModel model) => string.Join('\n', (string[])
    [
        $"roles: {string.Join("; ", model.Roles.Select((role, i) => $"{i} active {role.Active}, signed in {role.SignedIn}, anonymous {role.Anonymous}"))}",
        $"people: {string.Join("; ", model.People.Select((person, i) => $"{i + 1} active {person.Active}, parent {person.Parent}, roles {person.Roles:b}"))}",
        $"accounts: {Print(model.Accounts)}  cases: {Print(model.Cases)}  tasks: {Print(model.Tasks)}  notes: {Print(model.Notes)}",
        $"tags of cases: {string.Join(',', model.CaseTags)}  people of cases: {string.Join(',', model.CasePeople)}",
        .. model.Permissions.Select((permission, i) => $"{i}: {permission.Scope} on {PortalModel.Tables[permission.Table]}, {(Rights)permission.Rights}, roles {permission.Roles:b}, active {permission.Active}, relationship {permission.Relationship}, parent {permission.Parent % model.Permissions.Length}"),
    ]);

    private static string Print(RowModel[] rows) => string.Join(' ', rows.Select(row => $"({string.Join(',', row.Links)})"));

    /// <summary>One world for each thread.</summary>
    private sealed class Worlds : IAsyncDisposable
    {
        private readonly List<AccessWorld> _all = [];
        private readonly ConcurrentBag<AccessWorld> _free = [];
        private readonly SemaphoreSlim _count = new(0);

        public static async Task<Worlds> StartAsync(PortalPlan[] portals)
        {
            var worlds = new Worlds();
            for (var i = 0; i < Threads; i++)
            {
                // Thousands of portals in a few seconds are no load that a real one would see.
                var world = await AccessWorld.StartAsync(portals: portals, prepare: d => d.Limits.RequestsPerFiveMinutes = int.MaxValue);
                worlds._all.Add(world);
                worlds.Return(world);
            }

            return worlds;
        }

        public async Task<AccessWorld> TakeAsync()
        {
            await _count.WaitAsync(AccessWorld.Token);
            return _free.TryTake(out var world) ? world : throw new InvalidOperationException("No world is free.");
        }

        public void Return(AccessWorld world)
        {
            _free.Add(world);
            _count.Release();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var world in _all) await world.DisposeAsync();
            _count.Dispose();
        }
    }
}
