using Portaqor.Definitions;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>A write under an access path whose last step includes the rows below: the row is reached after it by its new values, as without a hierarchy.</summary>
public sealed class PathWriteTests
{
    private const string All = "read create write append appendTo";

    /// <summary>The path reaches the folders of the own account with priority 1, and all folders below them.</summary>
    [Fact]
    public async Task A_write_keeps_the_row_within_the_path_and_the_rows_below()
    {
        await using var world = await AccessWorld.StartAsync(
            settings: PathTests.Settings("tree", All, "account via parentcustomerid", "smp_folder via smp_accountid+ | smp_priority = 1"),
            prepare: d => d.Table("smp_Folder", t => t.Lookup("smp_ParentId", "smp_folder", "smp_folder_parent", hierarchical: true)
                .Lookup("smp_AccountId", "account", "smp_account_smp_folder").Integer("smp_Priority"), name: "smp_Name"));
        var d = world.Dataverse;
        var (mine, theirs) = (d.Add("account", new { name = "mine" }), d.Add("account", new { name = "theirs" }));
        var ada = world.Contact(mine);
        var role = world.Site.Role("Agent");
        world.Site.Assign(ada, role);
        world.Site.Permission("choose accounts", "account", Scope.Global, Rights.Read | Rights.Append | Rights.AppendTo, [role]);
        var path = Rule.Path("tree");
        var links = new[] { Ask.Link("smp_accountid", "account", Rule.Baseline()), Ask.Link("smp_parentid", "smp_folder", path) };
        string[] access = ["smp_accountid", "smp_parentid", "smp_priority"];
        var update = Ask.Rules(path, Privilege.Write, "smp_folder", writes: ["smp_name", "smp_priority"], lookups: links, changesAccess: access);
        var create = Ask.Rules(path, Privilege.Create, "smp_folder", TargetKind.Create, writes: ["smp_name", "smp_priority"], lookups: links, changesAccess: access);

        Guid Root(string name) => d.Add("smp_folder", new { smp_name = name, smp_accountid = mine, smp_priority = 1 });
        Guid Below(Guid parent, string name) => d.Add("smp_folder", new { smp_name = name, smp_parentid = parent, smp_priority = 1 });
        var other = d.Add("smp_folder", new { smp_name = "of theirs", smp_accountid = theirs, smp_priority = 1 });
        var root = Root("root");
        var sub = Below(root, "sub");
        var leaf = Below(sub, "leaf");
        var second = Root("second");

        async Task<bool> Change(Guid id, object values)
        {
            world.Get<AccessFacts>().ClearAll();
            return await world.UpdateAsync(update, ada, id, values) is null;
        }

        async Task<bool> New(object values)
        {
            world.Get<AccessFacts>().ClearAll();
            var (id, refusal) = await world.CreateAsync(create, ada, values);
            Assert.Equal(id is null, refusal is not null);
            return id is not null;
        }

        // Out of reach: moved, cleared, out of the condition, detached, below itself.
        Assert.False(await Change(root, new { smp_accountid = theirs }));
        Assert.False(await Change(root, new { smp_accountid = (Guid?)null }));
        Assert.False(await Change(root, new { smp_priority = 2 }));
        Assert.False(await Change(sub, new { smp_parentid = (Guid?)null }));
        Assert.False(await Change(sub, new { smp_parentid = other }));
        Assert.False(await Change(sub, new { smp_parentid = sub }));
        Assert.False(await Change(sub, new { smp_parentid = leaf }));
        // A root below its own child, which gives up its account at the same time: nothing above the two is reached.
        Assert.False(await Change(root, new { smp_accountid = theirs, smp_parentid = leaf }));

        // Still reached: by another parent, by the own values, or unchanged.
        Assert.True(await Change(leaf, new { smp_name = "renamed" }));
        Assert.True(await Change(leaf, new { smp_priority = 2 }));
        Assert.True(await Change(leaf, new { smp_parentid = second }));
        Assert.True(await Change(sub, new { smp_parentid = (Guid?)null, smp_accountid = mine }));
        Assert.True(await Change(second, new { smp_accountid = theirs, smp_parentid = root }));

        // A new row by the same rule.
        Assert.True(await New(new { smp_name = "a", smp_accountid = mine, smp_priority = 1 }));
        Assert.True(await New(new { smp_name = "b", smp_parentid = root }));
        Assert.True(await New(new { smp_name = "c", smp_parentid = root, smp_accountid = theirs, smp_priority = 2 }));
        Assert.False(await New(new { smp_name = "d", smp_accountid = theirs, smp_priority = 1 }));
        Assert.False(await New(new { smp_name = "e", smp_accountid = mine, smp_priority = 2 }));
        Assert.False(await New(new { smp_name = "f", smp_accountid = mine }));
        Assert.False(await New(new { smp_name = "g", smp_parentid = other }));
        Assert.False(await New(new { smp_name = "h" }));
    }

    /// <summary>The account hierarchy of the contact, also where another permission lets the user of the contact hold the privileges.</summary>
    [Theory]
    [InlineData("classic", null)]
    [InlineData("enhanced", null)]
    [InlineData("enhanced", "PortalUser")]
    public async Task A_sub_account_cannot_be_detached_from_the_tree_of_the_path(string name, string? actAs)
    {
        await using var world = await AccessWorld.StartAsync(
            portals: [new PortalPlan("classic"), new PortalPlan("enhanced", DataModel.Enhanced, "Enhanced", ActAs: actAs)],
            settings: PathTests.Settings("tree", All, "account via parentcustomerid+"));
        var d = world.Dataverse;
        var site = world.Sites[name];
        var role = site.Role("Agent");
        var root = d.Add("account", new { name = "root" });
        var sub = d.Add("account", new { name = "sub", parentaccountid = root });
        var leaf = d.Add("account", new { name = "leaf", parentaccountid = sub });
        var other = d.Add("account", new { name = "other" });
        var ada = world.Contact(root, name, role);
        if (name == "enhanced")
        {
            site.MapUser(ada);
            site.Permission("all accounts", "account", Scope.Global, Rights.All, [role]);
        }

        var path = Rule.Path("tree");
        LinkRule[] parent = [Ask.Link("parentaccountid", "account", path)];
        var update = Ask.Rules(path, Privilege.Write, "account", writes: ["name"], lookups: parent, changesAccess: ["parentaccountid"]);
        var create = Ask.Rules(path, Privilege.Create, "account", TargetKind.Create, writes: ["name"], lookups: parent, changesAccess: ["parentaccountid"]);

        Assert.NotNull(await world.UpdateAsync(update, ada, sub, new { parentaccountid = (Guid?)null }, name));
        Assert.NotNull(await world.UpdateAsync(update, ada, sub, new { parentaccountid = other }, name));
        Assert.NotNull(await world.UpdateAsync(update, ada, sub, new { parentaccountid = leaf }, name));
        Assert.Null(await world.UpdateAsync(update, ada, leaf, new { parentaccountid = root }, name));
        Assert.Null(await world.UpdateAsync(update, ada, root, new { name = "renamed" }, name));

        Assert.Null((await world.CreateAsync(create, ada, new { name = "below root", parentaccountid = root }, name)).Refusal);
        Assert.NotNull((await world.CreateAsync(create, ada, new { name = "below other", parentaccountid = other }, name)).Refusal);
        Assert.NotNull((await world.CreateAsync(create, ada, new { name = "alone" }, name)).Refusal);
    }

    /// <summary>A level that was read first from the table of the write: what it gave can change with the write, so it cannot judge the row after it.</summary>
    [Fact]
    public async Task A_write_that_changes_what_was_read_first_is_refused()
    {
        await using var world = await AccessWorld.StartAsync(
            settings: PathTests.Settings("groups", All, "account via parentcustomerid+", "smp_group via smp_accountid", "account via smp_groupid"),
            prepare: d =>
            {
                d.Table("smp_Group", t => t.Lookup("smp_AccountId", "account", "smp_account_smp_group"), name: "smp_Name");
                d.Tables["account"].Lookup("smp_GroupId", "smp_group", "smp_group_account");
            });
        var d = world.Dataverse;
        var root = d.Add("account", new { name = "root" });
        var sub = d.Add("account", new { name = "sub", parentaccountid = root });
        var group = d.Add("smp_group", new { smp_name = "of sub", smp_accountid = sub });
        // Reached through the group of a sub account, which it is a part of itself.
        d.Update("account", sub, new { smp_groupid = group });
        var ada = world.Contact(root);
        var path = Rule.Path("groups");
        var update = Ask.Rules(path, Privilege.Write, "account", writes: ["name"], lookups: [Ask.Link("parentaccountid", "account", Rule.SignedIn())], changesAccess: ["parentaccountid"]);

        Assert.NotNull(await world.UpdateAsync(update, ada, sub, new { parentaccountid = (Guid?)null }));
        Assert.Null(await world.UpdateAsync(update, ada, sub, new { name = "renamed" }));
    }

    /// <summary>The paths of the random test. Folders and accounts both have a hierarchy.</summary>
    private static readonly (string Name, bool AccountsBelow, bool FoldersBelow, bool Condition)[] Shapes =
    [
        ("below", false, true, false), ("below-if", false, true, true), ("both", true, true, false), ("both-if", true, true, true), ("flat", true, false, true),
    ];

    // Cycle through every earlier row and no parent. The first model has just roots, the next one is a chain.
    private static Guid? LinkAt(List<Guid> candidates, int turn)
    {
        var offset = turn % (candidates.Count + 1);
        return offset == 0 ? null : candidates[^offset];
    }

    private static int Depth(AccessWorld world, List<Guid> rows, string table, string column)
    {
        var id = rows[^1];
        var depth = 1;
        while (world.Dataverse.Find(table, id)!.LookupId(column) is { } parent)
        {
            Assert.True(depth < rows.Count, "A generated hierarchy contains a cycle.");
            id = parent;
            depth++;
        }

        return depth;
    }

    /// <summary>
    /// Different trees with random paths and writes. An update is accepted exactly when the row is reached before it and, by its new values, after it: it belongs to the
    /// last level itself, or its parent is reached and is not the row or below it. A new row the same way. What is reached is computed here from the stored
    /// rows, without anything of the product.
    /// </summary>
    [Fact]
    public async Task Random_writes_keep_a_row_within_a_path_with_rows_below()
    {
        var settings = new Dictionary<string, string?>();
        foreach (var shape in Shapes)
        {
            var folders = $"smp_folder via smp_accountid{(shape.FoldersBelow ? "+" : "")}{(shape.Condition ? " | smp_priority = 1" : "")}";
            foreach (var (key, value) in PathTests.Settings(shape.Name, All, $"account via parentcustomerid{(shape.AccountsBelow ? "+" : "")}", folders)) settings[key] = value;
        }

        foreach (var (key, value) in PathTests.Settings("accounts", All, "account via parentcustomerid+")) settings[key] = value;
        await using var world = await AccessWorld.StartAsync(
            settings: settings,
            prepare: d =>
            {
                d.Limits.RequestsPerFiveMinutes = int.MaxValue;
                d.Table("smp_Folder", t => t.Lookup("smp_ParentId", "smp_folder", "smp_folder_parent", hierarchical: true)
                    .Lookup("smp_AccountId", "account", "smp_account_smp_folder").Integer("smp_Priority"), name: "smp_Name");
            });
        var d = world.Dataverse;
        var random = new Random(20261226);
        T Pick<T>(IReadOnlyList<T> from) => from[random.Next(from.Count)];
        Guid? Maybe(IReadOnlyList<Guid> from) => random.Next(4) == 0 ? null : Pick(from);
        Guid? Above(Guid id, string table, string column) => d.Find(table, id)!.LookupId(column);

        bool IsAtOrBelow(Guid? id, Guid top, string table, string column)
        {
            for (var steps = 0; id is { } at && steps < 100; steps++, id = Above(at, table, column))
                if (at == top) return true;
            return false;
        }

        HashSet<Guid> Closure(string table, string column, IEnumerable<Guid> roots)
        {
            var found = roots.ToHashSet();
            while (d.Rows(table).Where(row => row.LookupId(column) is { } up && found.Contains(up) && !found.Contains(row.Id)).Select(row => row.Id).ToList() is { Count: > 0 } more) found.UnionWith(more);
            return found;
        }

        HashSet<int> accountDepths = [], folderDepths = [];
        var (accepted, refused, models) = (0, 0, 0);
        for (; models < 60; models++)
        {
            var accounts = new List<Guid>();
            for (var i = 0; i < 6; i++) accounts.Add(d.Add("account", new { name = $"a{i}", parentaccountid = LinkAt(accounts, models) }));
            var own = Pick(accounts);
            var ada = world.Contact(own);
            var folders = new List<Guid>();
            for (var i = 0; i < 8; i++)
            {
                folders.Add(d.Add("smp_folder", new
                {
                    smp_name = $"f{i}",
                    smp_parentid = LinkAt(folders, models),
                    smp_accountid = LinkAt(accounts, models + i),
                    smp_priority = random.Next(3) == 0 ? 2 : 1,
                }));
            }

            accountDepths.Add(Depth(world, accounts, "account", "parentaccountid"));
            folderDepths.Add(Depth(world, folders, "smp_folder", "smp_parentid"));
            var shape = Pick(Shapes);
            var tree = random.Next(4) == 0;
            var (table, up, name) = tree ? ("account", "parentaccountid", "accounts") : ("smp_folder", "smp_parentid", shape.Name);
            var rows = tree ? accounts : folders;
            var path = Rule.Path(name);
            var links = tree
                ? [Ask.Link("parentaccountid", "account", Rule.SignedIn())]
                : new[] { Ask.Link("smp_accountid", "account", Rule.SignedIn()), Ask.Link("smp_parentid", "smp_folder", Rule.SignedIn()) };
            string[] access = tree ? [up] : ["smp_accountid", "smp_parentid", "smp_priority"];
            string[] writes = tree ? ["name"] : ["smp_name", "smp_priority"];
            var update = Ask.Rules(path, Privilege.Write, table, writes: writes, lookups: links, changesAccess: access);
            var create = Ask.Rules(path, Privilege.Create, table, TargetKind.Create, writes: writes, lookups: links, changesAccess: access);

            HashSet<Guid> Accounts() => shape.AccountsBelow || tree ? Closure("account", "parentaccountid", [own]) : [own];
            bool Belongs(Guid? account, int? priority) => account is { } of && Accounts().Contains(of) && (!shape.Condition || priority == 1);
            HashSet<Guid> Reached()
            {
                if (tree) return Accounts();
                var direct = d.Rows("smp_folder").Where(row => Belongs(row.LookupId("smp_accountid"), row["smp_priority"] as int?)).Select(row => row.Id);
                return shape.FoldersBelow ? Closure("smp_folder", up, direct) : [.. direct];
            }

            for (var k = 0; k < 20; k++)
            {
                var id = Pick(rows);
                var isNew = random.Next(4) == 0;
                var values = new Dictionary<string, object?>();
                if (random.Next(2) == 0) values[up] = Maybe(rows);
                if (!tree && random.Next(2) == 0) values["smp_accountid"] = Maybe(accounts);
                if (!tree && random.Next(3) == 0) values["smp_priority"] = random.Next(2) + 1;
                if (isNew) foreach (var empty in values.Where(entry => entry.Value is null).Select(entry => entry.Key).ToList()) values.Remove(empty);
                if (isNew || values.Count == 0) values[tree ? "name" : "smp_name"] = "written";

                var reached = Reached();
                object? After(string column) => values.TryGetValue(column, out var set) ? set : isNew ? null : column == "smp_priority" ? d.Find(table, id)![column] : Above(id, table, column);
                var parent = (Guid?)After(up);
                var itself = tree ? !isNew && id == own : Belongs((Guid?)After("smp_accountid"), (int?)After("smp_priority"));
                var changesWhatCounts = values.Keys.Any(column => access.Contains(column) && !Equals(values[column], isNew ? null : column == "smp_priority" ? d.Find(table, id)![column] : Above(id, table, column)));
                var after = itself || ((tree || shape.FoldersBelow) && parent is { } p && reached.Contains(p) && (isNew || !IsAtOrBelow(p, id, table, up)));
                var expected = isNew ? after : reached.Contains(id) && (after || !changesWhatCounts);

                world.Get<AccessFacts>().ClearAll();
                var about = $"model {models} {(tree ? "accounts" : shape.Name)} {(isNew ? "create" : "update")} of row {rows.IndexOf(id)}: {string.Join(", ", values.Select(entry => $"{entry.Key}={(entry.Value is Guid g ? $"#{rows.IndexOf(g)}/{accounts.IndexOf(g)}" : entry.Value ?? "null")}"))}";
                bool done;
                if (isNew)
                {
                    var (made, refusal) = await world.CreateAsync(create, ada, values);
                    done = made is not null;
                    Assert.True(done == expected, $"{about}: expected {expected}, {refusal?.Message}");
                    if (made is { } row) d.Delete(table, row);
                }
                else
                {
                    var before = values.Keys.ToDictionary(column => column, column => d.Find(table, id)![column]);
                    var refusal = await world.UpdateAsync(update, ada, id, values);
                    done = refusal is null;
                    Assert.True(done == expected, $"{about}: expected {expected}, {refusal?.Message}");
                    if (done)
                    {
                        Assert.True(Reached().Contains(id), $"{about}: accepted, and the row is not reached any more");
                        d.Update(table, id, before);
                    }
                }

                if (done) accepted++;
                else refused++;
            }

            // Children before parents, so that no lookup is left behind.
            foreach (var folder in Enumerable.Reverse(folders)) d.Delete("smp_folder", folder);
            d.Delete("contact", ada);
            foreach (var account in Enumerable.Reverse(accounts)) d.Delete("account", account);
        }

        // Exercise both roots and paths through every row of each hierarchy.
        Assert.Contains(1, accountDepths);
        Assert.Contains(6, accountDepths);
        Assert.Contains(1, folderDepths);
        Assert.Contains(8, folderDepths);
        Assert.True(accepted > 100 && refused > 100, $"{models} models: {accepted} accepted, {refused} refused");
    }
}
