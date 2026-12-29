using CsCheck;
using Portaqor.TestKit;
using Reference = Portaqor.Testing.Reference;

namespace Portaqor.IntegrationTests.Threshold;

internal sealed record RoleModel(bool Active, bool SignedIn, bool Anonymous);

/// <summary><c>Parent</c>: 0 for none, then accounts, then contacts. <c>Roles</c>: one bit for each role.</summary>
internal sealed record PersonModel(bool Active, int Parent, int Roles);

/// <summary><c>Links</c>: one number for each lookup of the table, 0 for empty.</summary>
internal sealed record RowModel(int[] Links);

/// <summary><c>Relationship</c>: one of those that fit the two tables, or a wrong one. <c>Parent</c>: another permission, also itself.</summary>
internal sealed record GeneratedPermission(int Table, Scope Scope, int Rights, int Roles, bool Active, int Relationship, int Parent);

/// <summary>
/// A generated portal: people, rows, web roles and table permissions, with everything that administrators get wrong. Small numbers instead of IDs, so
/// that a failing example can be read.
/// </summary>
internal sealed record PortalModel(RoleModel[] Roles, PersonModel[] People, RowModel[] Accounts, RowModel[] Cases, RowModel[] Tasks, RowModel[] Notes, int[] CaseTags, int[] CasePeople, GeneratedPermission[] Permissions)
{
    public static readonly string[] Tables = ["contact", "account", "smp_case", "smp_task", "annotation", "smp_tag"];

    /// <summary>Keep the model and seed for failures. The comparisons never read the HTTP history of earlier models.</summary>
    public static void Prepare(FakeDataverse dataverse)
    {
        dataverse.Limits.RequestsPerFiveMinutes = int.MaxValue;
        dataverse.Requests.Capture = new() { Limit = 0 };
    }

    /// <summary>Every relationship of these tables, by the names of its ends.</summary>
    private static readonly (string One, string Other, string Name)[] Relationships =
    [
        ("contact", "account", "contact_customer_accounts"), ("contact", "contact", "contact_customer_contacts"), ("account", "account", "account_parent_account"),
        ("account", "contact", "account_primary_contact"), ("smp_case", "account", "smp_account_smp_case"), ("smp_case", "contact", "smp_contact_smp_case"),
        ("smp_case", "smp_case", "smp_case_parent"), ("smp_case", "account", "smp_case_customer_account"), ("smp_case", "contact", "smp_case_customer_contact"),
        ("smp_case", "smp_case", "smp_case_case"), ("smp_case", "contact", "smp_case_contact"), ("smp_case", "smp_tag", "smp_case_tag"),
        ("smp_task", "smp_case", "smp_case_smp_task"), ("smp_task", "contact", "smp_contact_smp_task"), ("annotation", "smp_case", "smp_case_Annotations"),
        ("annotation", "account", "Account_Annotation"), ("annotation", "contact", "Contact_Annotation"),
    ];

    private const int Many = 3;

    private static Gen<GeneratedPermission> Permission { get; } =
        from table in Gen.Int[0, Tables.Length - 1]
        from scope in Gen.Frequency((2, Gen.Const(Scope.Global)), (3, Gen.Const(Scope.Contact)), (3, Gen.Const(Scope.Account)), (1, Gen.Const(Scope.Self)), (8, Gen.Const(Scope.Parent)))
        from rights in Gen.Int[0, 63]
        from read in Gen.Int[0, 5]
        from roles in Gen.Frequency((1, Gen.Const(0)), (4, Gen.Int[1, 15]))
        from active in Gen.Frequency((12, Gen.Const(true)), (1, Gen.Const(false)))
        from relationship in Gen.Int[0, 11]
        from parent in Gen.Int[0, 7]
        select new GeneratedPermission(table, scope, read > 0 ? rights | 1 : rights, roles, active, relationship, parent);

    public static Gen<PortalModel> Generator { get; } =
        from roles in Gen.Select(Gen.Frequency((8, Gen.Const(true)), (1, Gen.Const(false))), Gen.Frequency((1, Gen.Const(true)), (6, Gen.Const(false))), Gen.Frequency((1, Gen.Const(true)), (9, Gen.Const(false))), (a, s, n) => new RoleModel(a, s, n)).Array[1, 4]
        from people in Gen.Select(Gen.Frequency((9, Gen.Const(true)), (1, Gen.Const(false))), Gen.Int[0, 2 * Many], Gen.Int[0, 15], (active, parent, mine) => new PersonModel(active, parent, mine)).Array[Many]
        from accounts in Rows(Many, Many, Many)
        from cases in Rows(4, Many, Many, 4, 2 * Many)
        from tasks in Rows(4, 4, Many)
        from notes in Rows(4, 4 + (2 * Many))
        from caseTags in Gen.Int[0, 7].Array[4]
        from casePeople in Gen.Int[0, 7].Array[4]
        from permissions in Permission.Array[1, 8]
        select new PortalModel(roles, people, accounts, cases, tasks, notes, caseTags, casePeople, permissions);

    private static Gen<RowModel[]> Rows(int count, params int[] links) =>
        links.Aggregate(Gen.Const(Array.Empty<int>()), (all, most) => Gen.Select(all, Gen.Int[0, most], (known, next) => (int[])[.. known, next])).Select(values => new RowModel(values)).Array[count];

    /// <summary>Writes the model into a portal and its Dataverse. The IDs are those of <see cref="PortalRows"/>.</summary>
    public PortalRows Write(FakeDataverse d, PowerPagesSite site, bool hasMappedUsers)
    {
        var rows = new PortalRows();
        Guid?[] accounts = [null, .. Ids(Many)], contacts = [null, .. Ids(Many)], cases = [null, .. Ids(Cases.Length)], tags = [.. Ids(Many)];
        Reference? Account(int i) => accounts[i] is { } id ? new Reference("account", id) : null;
        Reference? AccountOrContact(int i) => i == 0 ? null : i <= Many ? Account(i) : new Reference("contact", contacts[i - Many]!.Value);
        // First without links, because rows point to each other in both directions.
        for (var i = 1; i <= Many; i++)
        {
            rows.Add(d, "account", accounts[i]!.Value, new { name = $"account {i}" });
            rows.Add(d, "contact", contacts[i]!.Value, new { lastname = $"contact {i}", statecode = People[i - 1].Active ? 0 : 1, statuscode = People[i - 1].Active ? 1 : 2 });
            rows.Add(d, "smp_tag", tags[i - 1]!.Value, new { smp_name = $"tag {i}" });
        }

        for (var i = 0; i < Cases.Length; i++) rows.Add(d, "smp_case", cases[i + 1]!.Value, new { smp_title = $"case {i + 1}" });
        for (var i = 0; i < Many; i++)
        {
            d.Update("account", accounts[i + 1]!.Value, new { parentaccountid = accounts[Accounts[i].Links[0]], primarycontactid = contacts[Accounts[i].Links[1]] });
            d.Update("contact", contacts[i + 1]!.Value, new { parentcustomerid = AccountOrContact(People[i].Parent) });
        }

        for (var i = 0; i < Cases.Length; i++)
        {
            var (id, links) = (cases[i + 1]!.Value, Cases[i].Links);
            d.Update("smp_case", id, new { smp_accountid = accounts[links[0]], smp_contactid = contacts[links[1]], smp_parentcaseid = cases[links[2]], smp_customerid = AccountOrContact(links[3]) });
            for (var k = 0; k < Many; k++)
            {
                if ((CaseTags[i] >> k & 1) == 1) d.Link("smp_case_tag", id, tags[k]!.Value);
                if ((CasePeople[i] >> k & 1) == 1) d.Link("smp_case_contact", id, contacts[k + 1]!.Value);
            }
        }

        foreach (var task in Tasks) rows.Add(d, "smp_task", Guid.CreateVersion7(), new { smp_name = "task", smp_caseid = cases[task.Links[0]], smp_contactid = contacts[task.Links[1]] });
        foreach (var note in Notes)
        {
            Reference? about = note.Links[0] > 4 ? AccountOrContact(note.Links[0] - 4) : cases[note.Links[0]] is { } id ? new Reference("smp_case", id) : null;
            rows.Add(d, "annotation", Guid.CreateVersion7(), new { subject = "note", objectid = about });
        }

        var roles = Roles.Select((role, i) => rows.Role(site, $"role {i}", role)).ToList();
        for (var i = 0; i < Many; i++)
        {
            site.Assign(contacts[i + 1]!.Value, [.. roles.Where((_, k) => (People[i].Roles >> k & 1) == 1)]);
            if (hasMappedUsers) rows.Users.Add(site.MapUser(contacts[i + 1]!.Value));
        }

        var permissions = Ids(Permissions.Length);
        for (var i = 0; i < Permissions.Length; i++)
        {
            var permission = Permissions[i];
            var parent = permission.Parent % Permissions.Length;
            var table = permission.Scope is Scope.Self ? "contact" : Tables[permission.Table];
            var upper = permission.Scope switch { Scope.Contact => "contact", Scope.Account => "account", Scope.Parent => Permissions[parent].Scope is Scope.Self ? "contact" : Tables[Permissions[parent].Table], _ => null };
            rows.Permissions.Add(site.Permission(
                $"permission {i}", table, permission.Scope, (Rights)permission.Rights, roles.Where((_, k) => (permission.Roles >> k & 1) == 1), upper is null ? null : Relationship(table, upper, permission.Relationship),
                permission.Scope is Scope.Parent ? permissions[parent] : null, permission.Active, permissions[i]));
        }

        rows.Contacts.AddRange(contacts.OfType<Guid>());
        return rows;
    }

    private static string Relationship(string table, string upper, int choice)
    {
        var fitting = Relationships.Where(link => (link.One == table && link.Other == upper) || (link.One == upper && link.Other == table)).ToList();
        // Now and then one of other tables, or none at all.
        return choice == 0 ? "smp_missing" : choice == 1 || fitting.Count == 0 ? Relationships[choice].Name : fitting[choice % fitting.Count].Name;
    }

    private static List<Guid> Ids(int count) => [.. Enumerable.Range(0, count).Select(_ => Guid.CreateVersion7())];
}

/// <summary>What a model has written, to take it away again.</summary>
internal sealed class PortalRows
{
    private readonly List<(string Table, Guid Id)> _rows = [];

    public List<Guid> Contacts { get; } = [];

    public List<Guid> Permissions { get; } = [];

    public List<Guid> Users { get; } = [];

    public void Add(FakeDataverse d, string table, Guid id, object values)
    {
        d.Add(table, id, values);
        _rows.Add((table, id));
    }

    public Guid Role(PowerPagesSite site, string name, RoleModel role)
    {
        var id = site.Role(name, active: role.Active, authenticated: role.SignedIn, anonymous: role.Anonymous);
        _rows.Add((site.Model == DataModel.Standard ? "adx_webrole" : "powerpagecomponent", id));
        return id;
    }

    public void Delete(FakeDataverse d, PowerPagesSite site)
    {
        foreach (var permission in Permissions) d.Delete(site.Model == DataModel.Standard ? "adx_entitypermission" : "powerpagecomponent", permission);
        foreach (var (table, id) in Enumerable.Reverse(_rows).Where(row => d.Find(row.Table, row.Id) is not null)) d.Delete(table, id);
        if (Users.Count == 0) return;
        foreach (var mapping in d.Rows("powerpagesusermapping")) d.Delete("powerpagesusermapping", mapping.Id);
        foreach (var user in Users) d.Delete("systemuser", user);
    }
}
