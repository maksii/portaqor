using CsCheck;
using Portaqor.Definitions;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Reference = Portaqor.Testing.Reference;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>
/// The same random portals, once with <c>ActAs</c> "Application" and once "PortalUser": the same random writes, also after the portal's generated
/// privileges have fallen behind. A write that the application is allowed to make must be one that the user of the contact could make too, and
/// every accepted write is one that the permissions allow.
/// </summary>
public sealed class WriteDifferentialTests(ITestOutputHelper output)
{
    private const int Models = 25;

    private static readonly string[] CaseLinks = ["smp_accountid", "smp_contactid", "smp_parentcaseid", "smp_customerid"];

    [Fact]
    public async Task Writes_with_the_application_never_exceed_the_mapped_user()
    {
        var problems = new Dictionary<string, (int Count, string Example)>();
        var (both, neither, appOnly, userOnly, models) = (0, 0, 0, 0, 0);
        var (askedYes, askedNo) = (0, 0);
        await using var user = await AccessWorld.StartAsync(
            portals: [new PortalPlan("enhanced", DataModel.Enhanced, "Enhanced", ActAs: "PortalUser")],
            prepare: d => d.Limits.RequestsPerFiveMinutes = int.MaxValue);
        await using var app = await AccessWorld.StartAsync(portals: [new PortalPlan("enhanced", DataModel.Enhanced, "Enhanced")], like: user);
        var (site, d) = (user.Site, user.Dataverse);

        var caseLookups = new[]
        {
            Ask.Link("smp_accountid", "account", Rule.Baseline()), Ask.Link("smp_contactid", "contact", Rule.Baseline()), Ask.Link("smp_parentcaseid", "smp_case", Rule.Baseline()),
        };
        var updateCase = Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"], lookups: caseLookups, changesAccess: ["smp_accountid", "smp_contactid", "smp_parentcaseid"]);
        var updateTitle = Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"]);
        var updateTask = Ask.Rules(Rule.Baseline(), Privilege.Write, "smp_task", writes: ["smp_name"], lookups:
        [Ask.Link("smp_caseid", "smp_case", Rule.Baseline()), Ask.Link("smp_contactid", "contact", Rule.Baseline())], changesAccess: ["smp_caseid", "smp_contactid"]);
        var updateNote = Ask.Rules(Rule.Baseline(), Privilege.Write, "annotation", writes: ["subject"]);
        var createCase = Ask.Rules(Rule.Baseline(), Privilege.Create, target: TargetKind.Create, writes: ["smp_title"], lookups: caseLookups, changesAccess: ["smp_accountid", "smp_contactid", "smp_parentcaseid"]);
        var createNote = Ask.Rules(Rule.Baseline(), Privilege.Create, "annotation", TargetKind.Create, writes: ["subject"],
            under: new UnderRule("objectid", "smp_case", input => ((CaseInput)input).CaseId));
        var createTask = Ask.Rules(Rule.Baseline(), Privilege.Create, "smp_task", TargetKind.Create, writes: ["smp_name"],
            under: new UnderRule("smp_caseid", "smp_case", input => ((CaseInput)input).CaseId), lookups: [Ask.Link("smp_contactid", "contact", Rule.Baseline())], changesAccess: ["smp_contactid"]);
        var deleteTask = Ask.Rules(Rule.Baseline(), Privilege.Delete, "smp_task", deletesChildRows: true);
        var deleteNote = Ask.Rules(Rule.Baseline(), Privilege.Delete, "annotation", deletesChildRows: true);
        var linkTag = Ask.Rules(Rule.Baseline(), Privilege.Write, links: [Ask.Link("smp_case_tag", "smp_tag", Rule.Baseline())], changesAccess: ["smp_case_tag"]);
        var linkPerson = Ask.Rules(Rule.Baseline(), Privilege.Write, links: [Ask.Link("smp_case_contact", "contact", Rule.Baseline())], changesAccess: ["smp_case_contact"]);

        bool Linked(string name, Guid first, Guid second) => d.Rows(name).Any(r => r.Values.Values.Contains(first) && r.Values.Values.Contains(second));

        string Short(string? text) => System.Text.RegularExpressions.Regex.Replace(text ?? "", "[0-9a-f]{8}-[0-9a-f-]{27}", "#");

        void Note(string key, string example)
        {
            var (count, first) = problems.GetValueOrDefault(key);
            problems[key] = (count + 1, first ?? example);
        }

        void Must(bool holds, string what, string mode, string example)
        {
            if (!holds) Note($"ORACLE {mode} {what}", example);
        }

        for (var i = 0; i < Models; i++)
        {
            var model = PortalModel.Generator.Generate(new PCG((uint)i, 450045), null, out var _);
            var random = new Random(i * 7919 + 3);
            model = model with
            {
                Permissions = [.. model.Permissions.Select(permission => random.Next(3) == 0 ? permission : permission with { Rights = random.Next(2) == 0 ? 63 : permission.Rights | random.Next(64) | 1, Roles = permission.Roles | 1 })],
                People = [.. model.People.Select(person => random.Next(5) == 0 ? person : person with { Active = true, Roles = person.Roles | 1 })],
            };
            var rows = model.Write(d, site, hasMappedUsers: true);
            var extra = new List<(string, Guid)>();
            try
            {
                var roles = d.Rows("powerpagecomponent").Where(row => row["name"] is string name && name.StartsWith("role ", StringComparison.Ordinal)).Select(row => row.Id).ToList();
                foreach (var table in PortalModel.Tables)
                {
                    if (random.Next(5) == 0) continue;
                    var rights = random.Next(2) == 0 ? Rights.All : (Rights)(random.Next(64) | random.Next(64));
                    rows.Permissions.Add(site.Permission($"wide {table}", table, Scope.Global, rights | (random.Next(4) == 0 ? 0 : Rights.Read), [.. roles.Where(_ => random.Next(4) != 0).DefaultIfEmpty(roles[0])]));
                }

                // Some notes below cases, so that they can be changed.
                foreach (var row in d.Rows("smp_case").Take(3)) extra.Add(("annotation", d.Add("annotation", new { subject = "x", objectid = new Reference("smp_case", row.Id) })));

                for (var round = 0; round < 2; round++)
                {
                    user.Get<AccessFacts>().ClearAll();
                    app.Get<AccessFacts>().ClearAll();
                    var cases = d.Rows("smp_case").Select(row => row.Id).ToList();
                    var tasks = d.Rows("smp_task").Select(row => row.Id).ToList();
                    var notes = d.Rows("annotation").Select(row => row.Id).ToList();
                    var accounts = d.Rows("account").Select(row => row.Id).ToList();
                    var tags = d.Rows("smp_tag").Select(row => row.Id).ToList();
                    var people = rows.Contacts;
                    Guid Pick(List<Guid> from) => from[random.Next(from.Count)];
                    Guid? Maybe(List<Guid> from) => random.Next(5) == 0 ? null : Pick(from);

                    foreach (var contact in rows.Contacts)
                    {
                        for (var k = 0; k < 40; k++)
                        {
                            var kind = random.Next(12);
                            var (caseId, taskId, noteId) = (Pick(cases), Pick(tasks), Pick(notes));
                            var other = kind switch { 10 => Pick(tags), 11 => Pick(people), _ => Guid.Empty };
                            var column = new[] { "smp_accountid", "smp_contactid", "smp_parentcaseid" }[random.Next(3)];
                            var target = column == "smp_accountid" ? Maybe(accounts) : column == "smp_contactid" ? Maybe(people) : Maybe(cases);
                            var taskColumn = random.Next(2) == 0 ? "smp_caseid" : "smp_contactid";
                            var taskTarget = taskColumn == "smp_caseid" ? Maybe(cases) : Maybe(people);
                            var createValues = new Dictionary<string, object?> { ["smp_title"] = "new" };
                            foreach (var (name, pool) in new[] { ("smp_accountid", accounts), ("smp_contactid", people), ("smp_parentcaseid", cases) })
                                if (random.Next(3) == 0) createValues[name] = Pick(pool);
                            Guid? person = random.Next(2) == 0 ? null : random.Next(2) == 0 ? contact : Pick(people);
                            var unlink = random.Next(3) == 0;

                            // The state before, to put it back.
                            async Task<(bool Done, string Why)> Run(AccessWorld world)
                            {
                                var mode = world == app ? "app" : "user";
                                var where = $"model {i} round {round} kind {kind} contact {contact}";
                                bool May(Rights right, string table, Guid id) => site.Allows(contact, right, table, id);
                                string Table(string name) => name == "smp_accountid" ? "account" : name == "smp_contactid" ? "contact" : "smp_case";
                                try
                                {
                                    switch (kind)
                                    {
                                        case 0 or 1:
                                        {
                                            var before = d.Find("smp_case", caseId)![column];
                                            var was = (May(Rights.Write, "smp_case", caseId), May(Rights.AppendTo, "smp_case", caseId), May(Rights.Read, "smp_case", caseId),
                                                before is Reference old && May(Rights.Append, old.Table, old.Id), target is { } n && May(Rights.Append, Table(column), n));
                                            var refusal = await world.UpdateAsync(updateCase, contact, caseId, new Dictionary<string, object?> { [column] = target });
                                            if (refusal is null)
                                            {
                                                var changes = d.Find("smp_case", caseId)!.LookupId(column) != (before as Reference?)?.Id;
                                                Must(was.Item1 && was.Item3, "update-case write/read before", mode, where);
                                                Must(May(Rights.Write, "smp_case", caseId) && May(Rights.Read, "smp_case", caseId), "update-case write/read after", mode, where);
                                                if (changes)
                                                {
                                                    Must(was.Item2 && May(Rights.AppendTo, "smp_case", caseId), "update-case appendto row", mode, where);
                                                    if (before is Reference) Must(was.Item4, "update-case append old target", mode, where + " " + column);
                                                    if (target is not null) Must(was.Item5, "update-case append new target", mode, where + " " + column);
                                                }

                                                d.Update("smp_case", caseId, new Dictionary<string, object?> { [column] = before });
                                            }
                                            return (refusal is null, refusal?.Message ?? "");
                                        }
                                        case 2:
                                        {
                                            var table = unlink ? "smp_case" : "annotation";
                                            var refusal = await world.UpdateAsync(table == "smp_case" ? updateTitle : updateNote, contact, table == "smp_case" ? caseId : noteId,
                                                table == "smp_case" ? new { smp_title = "changed" } : (object)new { subject = "changed" });
                                            if (refusal is null) Must(May(Rights.Write, table, table == "smp_case" ? caseId : noteId), "update-title " + table, mode, where);
                                            return (refusal is null, table + " " + refusal?.Message);
                                        }
                                        case 3:
                                        {
                                            var before = d.Find("smp_task", taskId)![taskColumn];
                                            var was = (May(Rights.Write, "smp_task", taskId), May(Rights.AppendTo, "smp_task", taskId), before is Reference old && May(Rights.Append, old.Table, old.Id),
                                                taskTarget is { } n && May(Rights.Append, taskColumn == "smp_caseid" ? "smp_case" : "contact", n));
                                            var refusal = await world.UpdateAsync(updateTask, contact, taskId, new Dictionary<string, object?> { [taskColumn] = taskTarget });
                                            if (refusal is null)
                                            {
                                                Must(was.Item1 && May(Rights.Write, "smp_task", taskId), "update-task write", mode, where);
                                                if (d.Find("smp_task", taskId)!.LookupId(taskColumn) != (before as Reference?)?.Id)
                                                {
                                                    Must(was.Item2 && May(Rights.AppendTo, "smp_task", taskId), "update-task appendto", mode, where);
                                                    if (before is Reference) Must(was.Item3, "update-task append old", mode, where + " " + taskColumn);
                                                    if (taskTarget is not null) Must(was.Item4, "update-task append new", mode, where + " " + taskColumn);
                                                }

                                                d.Update("smp_task", taskId, new Dictionary<string, object?> { [taskColumn] = before });
                                            }
                                            return (refusal is null, refusal?.Message ?? "");
                                        }
                                        case 4:
                                        {
                                            var (id, refusal) = await world.CreateAsync(createCase, contact, createValues);
                                            if (id is { } made)
                                            {
                                                var row = d.Find("smp_case", made)!;
                                                Must(May(Rights.Create, "smp_case", made) && May(Rights.Read, "smp_case", made), "create-case create/read", mode, where);
                                                var links = CaseLinks.Select(name => row[name]).OfType<Reference>().ToList();
                                                if (links.Count > 0) Must(May(Rights.AppendTo, "smp_case", made), "create-case appendto new row", mode, where);
                                                foreach (var link in links) Must(May(Rights.Append, link.Table, link.Id), "create-case append target " + link.Table, mode, where);
                                                d.Delete("smp_case", made);
                                            }
                                            return (refusal is null, (refusal?.Message ?? "") + " " + refusal?.InnerException?.Message);
                                        }
                                        case 5:
                                        {
                                            var (id, refusal) = await world.CreateAsync(createNote, contact, new { subject = "new" }, input: new CaseInput(caseId));
                                            if (id is { } made)
                                            {
                                                Must(May(Rights.Create, "annotation", made) && May(Rights.Read, "annotation", made), "create-note create/read", mode, where);
                                                Must(May(Rights.AppendTo, "annotation", made) && May(Rights.Append, "smp_case", caseId) && May(Rights.AppendTo, "smp_case", caseId), "create-note append pair", mode, where);
                                                d.Delete("annotation", made);
                                            }
                                            return (refusal is null, refusal?.Message ?? "");
                                        }
                                        case 6:
                                        {
                                            var values = new Dictionary<string, object?> { ["smp_name"] = "new" };
                                            if (person is { } who) values["smp_contactid"] = who;
                                            var (id, refusal) = await world.CreateAsync(createTask, contact, values, input: new CaseInput(caseId));
                                            if (id is { } made)
                                            {
                                                var row = d.Find("smp_task", made)!;
                                                Must(May(Rights.Create, "smp_task", made) && May(Rights.Read, "smp_task", made), "create-task create/read", mode, where);
                                                Must(May(Rights.AppendTo, "smp_task", made) && May(Rights.Append, "smp_case", caseId), "create-task parent append", mode, where);
                                                if (row["smp_contactid"] is Reference who2) Must(May(Rights.Append, "contact", who2.Id), "create-task append contact", mode, where);
                                                d.Delete("smp_task", made);
                                            }
                                            return (refusal is null, refusal?.Message ?? "");
                                        }
                                        case 7 or 8:
                                        {
                                            var (table, id, rules) = kind == 7 ? ("smp_task", taskId, deleteTask) : ("annotation", noteId, deleteNote);
                                            var row = d.Find(table, id)!;
                                            var keep = table == "smp_task"
                                                ? new Dictionary<string, object?> { ["smp_name"] = row["smp_name"], ["smp_caseid"] = row["smp_caseid"], ["smp_contactid"] = row["smp_contactid"] }
                                                : new Dictionary<string, object?> { ["subject"] = row["subject"], ["objectid"] = row["objectid"] };
                                            var may = May(Rights.Delete, table, id);
                                            var refusal = await world.DeleteAsync(rules, contact, id);
                                            if (refusal is null) Must(may, "delete " + table, mode, where);
                                            if (refusal is null) d.Add(table, id, keep);
                                            return (refusal is null, table + " " + refusal?.Message);
                                        }
                                        case 9:
                                            return (false, "skip");
                                        default:
                                        {
                                            var (rules, name) = kind == 10 ? (linkTag, "smp_case_tag") : (linkPerson, "smp_case_contact");
                                            var linked = Linked(name, caseId, other);
                                            if (unlink != linked) { if (unlink) d.Link(name, caseId, other); else d.Unlink(name, caseId, other); user.Get<AccessFacts>().ClearAll(); app.Get<AccessFacts>().ClearAll(); }
                                            var farTable = kind == 10 ? "smp_tag" : "contact";
                                            var may = May(Rights.Write, "smp_case", caseId) && May(Rights.AppendTo, "smp_case", caseId) && May(Rights.Append, farTable, other);
                                            var refusal = await world.LinkAsync(rules, contact, caseId, name, other, unlink);
                                            if (refusal is null) Must(may, (unlink ? "unlink " : "link ") + name, mode, where);
                                            // Back to what it was.
                                            if (linked != Linked(name, caseId, other)) { if (linked) d.Link(name, caseId, other); else d.Unlink(name, caseId, other); }
                                            return (refusal is null, (unlink ? "unlink " : "link ") + refusal?.Message);
                                        }
                                    }
                                }
                                catch (PortaqorException refusal)
                                {
                                    return (false, refusal.Message + " " + refusal.InnerException?.Message);
                                }
                            }

                            if (kind == 9) continue;
                            var state = random.Next();
                            // Rule.MayCreate is asked before a handler creates as the application, so its answer is the one of that way in both models.
                            bool?[] asked = [null, null];
                            if (kind is 4 or 5 or 6)
                            {
                                var values = new Dictionary<string, object?>(createValues);
                                if (kind == 5) values = new() { ["subject"] = "new", ["objectid"] = new RowReference("smp_case", caseId) };
                                if (kind == 6) values = new() { ["smp_name"] = "new", ["smp_caseid"] = caseId, ["smp_contactid"] = person };
                                asked = [await AskAsync(user), await AskAsync(app)];

                                async Task<bool?> AskAsync(AccessWorld world) =>
                                    await world.Access.MayCreateAsync(world.Call(null, contact), kind == 4 ? "smp_case" : kind == 5 ? "annotation" : "smp_task", values, AccessWorld.Token);
                            }

                            var asUser = await Run(user);
                            var asApp = await Run(app);
                            if (asked[0] is not null)
                            {
                                var real = asApp;
                                if (kind == 4 && createValues.Count < 4)
                                {
                                    // An operation needs Append To for the lookups that it declares, also when it writes none of them. So this one declares what is written.
                                    var exact = Ask.Rules(Rule.Baseline(), Privilege.Create, target: TargetKind.Create, writes: ["smp_title"],
                                        lookups: [.. caseLookups.Where(link => createValues.ContainsKey(link.Name))], changesAccess: ["smp_accountid", "smp_contactid", "smp_parentcaseid"]);
                                    var (made, refusal) = await app.CreateAsync(exact, contact, createValues);
                                    real = (made is not null, refusal?.Message ?? "");
                                    if (made is { } id)
                                    {
                                        Must(site.Allows(contact, Rights.Create, "smp_case", id), "may-create", "app", $"model {i} round {round}");
                                        d.Delete("smp_case", id);
                                    }
                                }

                                foreach (var answer in asked)
                                {
                                    if (answer is true) askedYes++; else askedNo++;
                                    if (answer != real.Done) Note($"may-create {kind} says {answer}: {Short(real.Why)}", $"model {i} round {round} contact {contact} case {caseId}");
                                }
                            }

                            if (asUser.Done && asApp.Done) both++;
                            else if (!asUser.Done && !asApp.Done) neither++;
                            else if (asUser.Done) userOnly++;
                            else
                            {
                                appOnly++;
                                Note($"kind {kind} round {round}: {Short(asUser.Why)}", $"model {i} contact {contact} case {caseId} column {column}");
                            }
                        }
                    }

                    if (round == 1) break;
                    // The portal falls behind: privileges are lost, permissions are switched off or lose rights, filters vanish.
                    site.Lagging = true;
                    foreach (var permission in rows.Permissions.Where(_ => random.Next(3) == 0))
                    {
                        if (random.Next(2) == 0) site.SetActive(permission, false);
                        else site.SetRights(permission, (Rights)random.Next(64));
                    }

                    foreach (var role in roles.Where(_ => random.Next(2) == 0))
                    {
                        for (var k = 0; k < 4; k++)
                        {
                            var table = PortalModel.Tables[random.Next(PortalModel.Tables.Length)];
                            site.SetPrivilege(role, (Rights)(1 << random.Next(6)), table, null);
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                Note($"crash {exception.GetType().Name}", $"model {i}: {exception}");
            }
            finally
            {
                site.Lagging = false;
                foreach (var (table, id) in extra) if (d.Find(table, id) is not null) d.Delete(table, id);
                rows.Delete(d, site);
                user.Get<AccessFacts>().ClearAll();
                app.Get<AccessFacts>().ClearAll();
                models++;
            }
        }

        output.WriteLine($"May create: yes {askedYes}, no {askedNo}");
        output.WriteLine($"{models} models: both {both}, neither {neither}, only application {appOnly}, only portal user {userOnly}");
        foreach (var (key, (count, example)) in problems.OrderByDescending(entry => entry.Value.Count)) output.WriteLine($"{count} x {key}\n    {example}");
        // Refusals that only the application way has are safe, and are counted above. A write that only it allows is in the problems.
        Assert.True(problems.Count == 0, string.Join('\n', problems.Select(entry => $"{entry.Value.Count} x {entry.Key}: {entry.Value.Example}")));
        Assert.True(both > 0 && neither > 0, $"both {both}, neither {neither}");
        Assert.True(askedYes > 100 && askedNo > 100, $"may create: yes {askedYes}, no {askedNo}");
    }
}
