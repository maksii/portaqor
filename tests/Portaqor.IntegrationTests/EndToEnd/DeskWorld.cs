using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Admin;
using Portaqor.IntegrationTests.Admin;
using Portaqor.IntegrationTests.Echo;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.EndToEnd;

internal sealed record DeskOptions
{
    /// <summary>Exercise a real application module against this test environment instead of the test desk.</summary>
    public Action<PortaqorBuilder>? Register { get; init; }

    public Dictionary<string, string?> Settings { get; init; } = [];

    /// <summary>Default: a new one. An address that a test can cut has to lead to it.</summary>
    public string? Database { get; init; }

    /// <summary>With the portal <c>partners</c> on the same Dataverse, and <c>shop</c> on another one where Ada's contact ID is somebody else.</summary>
    public bool HasMorePortals { get; init; }

    /// <summary>Time runs this much faster for everything that the product measures itself.</summary>
    public int Faster { get; init; } = 1;

    /// <summary>While it says so, the host gets no token for Dataverse, as when the token service is away.</summary>
    public Func<bool> IsTokenServiceAway { get; init; } = () => false;
}

/// <summary>
/// The whole product with the consumer <see cref="ServiceDesk"/>, a fake Dataverse with the people and permissions of <c>samples/environment</c>, an ERP
/// system, a receiver of webhooks and an identity provider for staff. No module has a stand-in.
/// </summary>
/// <remarks>
/// Ada manages the cases of her account and imports orders. Bram has the same account, reads its cases and approves imports. Cleo has another account.
/// </remarks>
internal sealed class DeskWorld : IAsyncDisposable
{
    public const string DataverseKey = "invented-webhook-key-for-tests-only";
    public const string ErpKey = "invented-erp-key";

    /// <summary>Of the webhooks in both directions.</summary>
    public static readonly string Secret = "whsec_" + Convert.ToBase64String(Encoding.UTF8.GetBytes("invented-secret-for-tests-only-32"));

    public static readonly Guid Ada = Contact(1), Bram = Contact(2), Cleo = Contact(3);
    public static readonly Guid North = Account(2), South = Account(4);
    public static readonly Guid OfAda = Case(1), OfBram = Case(2), OfCleo = Case(4);
    public static readonly Guid FirstOrder = new("04de4000-0000-4000-8000-000000000001");
    public static readonly Person Staff = new(new("5aff0000-0000-4000-8000-000000000001"), "Sana Admin");

    private static readonly string[] RoleNames = ["Case Manager", "Case Reader", "Order Desk", "Order Approver"];

    private readonly Dictionary<string, (FakePortal Portal, PowerPagesSite Website, Dictionary<string, Guid> Roles)> _portals = [];
    private readonly TelemetryRecorder _telemetry = new();
    private readonly List<IAsyncDisposable> _owned = [];
    private readonly List<Product> _instances = [];
    private FakeIdentityProvider _identity = null!;
    private NpgsqlDataSource _source = null!;
    // The data source leaves the password out of its connection string.
    private string _database = null!;

    public FakeDataverse Dataverse { get; private set; } = null!;

    /// <summary>The Dataverse of <c>shop</c>.</summary>
    public FakeDataverse Other { get; private set; } = null!;

    public FakeService Erp { get; private set; } = null!;

    public FakeReceiver Receiver { get; private set; } = null!;

    public Product First => _instances[0];

    /// <summary>Drops what the test itself keeps of the past, so that a measurement of memory sees the product.</summary>
    public void ForgetRecords()
    {
        foreach (var instance in _instances) instance.Logs.Clear();
        _telemetry.Clear();
        Dataverse.Requests.Clear();
        Receiver.Clear();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static Guid Contact(int number) => new($"0c000000-0000-4000-8000-{number:x12}");

    public static Guid Account(int number) => new($"0a000000-0000-4000-8000-{number:x12}");

    public static Guid Case(int number) => new($"ca5e0000-0000-4000-8000-{number:x12}");

    public static async Task<DeskWorld> StartAsync(PostgresFixture postgres, DeskOptions? options = null)
    {
        options ??= new DeskOptions();
        var world = new DeskWorld();
        try
        {
            await world.PrepareAsync(options);
            world._instances.Add(await Product.StartAsync(postgres, options.Register ?? Register, world.Options(options)));
            // Not through an address that a test cuts.
            world._database = options.Settings.GetValueOrDefault("Test:Database") ?? world.First.Database;
            world._source = NpgsqlDataSource.Create(world._database);
            return world;
        }
        catch
        {
            await world.DisposeAsync();
            throw;
        }
    }

    /// <summary>Another instance with the same portals and systems.</summary>
    /// <param name="database">Default: the same one.</param>
    /// <param name="settings">Added to those of the first instance.</param>
    public async Task<Product> AddInstanceAsync(string? database = null, params (string Key, string Value)[] settings)
    {
        var options = Options(new DeskOptions { Database = database, Settings = settings.ToDictionary(setting => setting.Key, setting => (string?)setting.Value) });
        _instances.Add(await First.StartAnotherAsync(database is null && settings.Length == 0 ? null : options));
        return _instances[^1];
    }

    /// <summary>A copy of the database, as a backup is that somebody restores. No instance may run meanwhile.</summary>
    public async Task<string> CopyDatabaseAsync()
    {
        _source.Clear();
        var copy = new NpgsqlConnectionStringBuilder(First.Database);
        var original = copy.Database;
        copy.Database = $"{original}_restored";
        await using var server = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(First.Database) { Database = "postgres", Pooling = false }.ConnectionString);
        await using var close = server.CreateCommand($"SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = '{original}'");
        await using var create = server.CreateCommand($"CREATE DATABASE \"{copy.Database}\" TEMPLATE \"{original}\"");
        await Eventually.PassesAsync(async () =>
        {
            // A stopped instance keeps its idle connections until it is disposed.
            await close.ExecuteNonQueryAsync(Token);
            await create.ExecuteNonQueryAsync(Token);
        });
        return copy.ConnectionString;
    }

    public ProductSite Site(string name = "customers") => First.Sites.Single(site => site.Name == name);

    /// <summary>A client for streams and reads.</summary>
    public HttpClient Client(Guid? contact, string site = "customers", Product? on = null) => (on ?? First).Client(contact, Site(site));

    public Task<PageAnswer> RunAsync(Guid? contact, string operation, object input, string? key = null, (string, byte[])? file = null, string site = "customers", Product? on = null, Uri? host = null) =>
        SendAsync(contact, $"operations/{operation}", input, key, file, site, host ?? (on ?? First).Url);

    /// <summary>Starts a job and returns its ID.</summary>
    public async Task<Guid> StartJobAsync(Guid? contact, string job, object input, string? key = null, (string, byte[])? file = null, Uri? host = null)
    {
        var answer = await SendAsync(contact, $"jobs/{job}", input, key, file, "customers", host ?? First.Url);
        Assert.True(answer.Status == 202, answer.Text);
        return answer.Json.GetProperty("id").GetGuid();
    }

    /// <summary>Answers a waiting job, or cancels it with <c>cancel</c>.</summary>
    public Task<PageAnswer> TellJobAsync(Guid contact, Guid job, string what, object input, Product? on = null) =>
        SendAsync(contact, $"jobs/{job}/{what}", input, null, null, "customers", (on ?? First).Url);

    public async Task<PageAnswer> JobAsync(Guid? contact, Guid job, Product? on = null)
    {
        using var client = Client(contact, on: on);
        return await PageAnswer.ReadAsync(await client.GetAsync(new Uri($"/v1/customers/jobs/{job}", UriKind.Relative), Token));
    }

    public async Task WaitForJobAsync(Guid contact, Guid job, string state, Product? on = null) => await Eventually.PassesAsync(async () =>
    {
        var answer = await JobAsync(contact, job, on);
        Assert.True(answer.Status == 200 && answer.Json.GetProperty("state").GetString() == state, answer.Text);
    }, TimeSpan.FromSeconds(20));

    /// <summary>An open page. Topics are given as cases, orders or jobs.</summary>
    public async Task<PageStream> OpenAsync(Guid? contact, Guid[]? cases = null, Guid[]? orders = null, Guid[]? jobs = null, Product? on = null, string? after = null, string site = "customers")
    {
        object[] scopes = [.. (cases ?? []).Select(key => new { name = "case", key }), .. (orders ?? []).Select(key => new { name = "order", key })];
        var body = new Dictionary<string, object> { ["scopes"] = scopes, ["jobs"] = jobs ?? [] };
        if (after is not null) body["after"] = after;
        PageStream? stream = null;
        // Shortly after its start an instance answers 503, and a page tries again.
        await Eventually.TrueAsync(async () => (stream = await PageStream.OpenAsync(Client(contact, site, on), site, body)).Status is not HttpStatusCode.ServiceUnavailable);
        await stream!.UntilAsync("ready");
        return stream;
    }

    /// <summary>Lets the roles count on every instance from the next call on, as the webhook about roles does.</summary>
    public void TakeRole(Guid contact, string role, string site = "customers") => _portals[site].Website.Unassign(contact, _portals[site].Roles[role]);

    /// <summary>Lets Dataverse tell the product about changes of a table, with the caller and events of the consumer.</summary>
    public void AddWebhook(string @event, string? table, params string[] messages)
    {
        foreach (var message in messages) Dataverse.AddWebhook(table, message, new Uri(First.Url, $"/v1/hooks/dataverse/{@event}"), "x-portaqor-key", DataverseKey);
    }

    /// <summary>A browser in which somebody of staff has signed in.</summary>
    public async Task<StaffBrowser> SignInStaffAsync()
    {
        _identity.Person = Staff;
        var browser = new StaffBrowser(First.Url, StaffSite.PublicUrl);
        var (status, address, text) = await browser.OpenAsync("/admin");
        Assert.True((int)status == 200 && address.AbsolutePath == "/admin", $"{status} {address} {text}\n{First.Logs}");
        return browser;
    }

    public async Task<T?> ScalarAsync<T>(string sql, params object[] values)
    {
        await using var command = _source.CreateCommand(sql);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return await command.ExecuteScalarAsync(Token) is T result ? result : default;
    }

    /// <summary>
    /// No flow leaves a token or secret in a log, a trace, a measurement or the database, and no name of a person in the first three. So every test of this
    /// folder looks for them at its end.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        // A stopped instance has written what it still had to write, such as the journal of refused calls, and has given back its connections.
        foreach (var instance in Enumerable.Reverse(_instances)) await instance.StopAsync();
        // Empty when the server cannot be asked just now, as when it is busy with the tests beside this one. Asked again, or nothing is searched.
        var stored = "";
        for (var since = TimeProvider.System.GetTimestamp(); _database is not null && stored.Length == 0 && TimeProvider.System.GetElapsedTime(since) < TimeSpan.FromSeconds(30);)
        {
            stored = await Product.StoredAsync(_database);
            if (stored.Length == 0) await Task.Delay(200, CancellationToken.None);
        }

        foreach (var instance in Enumerable.Reverse(_instances)) await instance.DisposeAsync();
        if (_source is not null) await _source.DisposeAsync();
        foreach (var owned in Enumerable.Reverse(_owned)) await owned.DisposeAsync();
        _telemetry.Dispose();

        // A world that did not start has nothing to look at.
        if (_source is null) return;
        Assert.Contains("\"environment\": \"main\"", stored, StringComparison.Ordinal);
        IReadOnlyList<string> secrets = [.. Leaks.Secrets, FakeIdentityProvider.ClientSecret];
        Leaks.AssertNone("log", string.Join('\n', _instances.Select(instance => instance.Logs.ToString())), [.. secrets, .. Leaks.People]);
        Leaks.AssertNone("telemetry", _telemetry.ToString(), [.. secrets, .. Leaks.People]);
        Leaks.AssertNone("database", stored, secrets);
    }

    /// <summary>A signature in the format of Standard Webhooks, written here so that the tests do not trust the code they test.</summary>
    public static string Sign(string id, string time, string body) =>
        "v1," + Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(Secret["whsec_".Length..]), Encoding.UTF8.GetBytes($"{id}.{time}.{body}")));

    /// <summary>What <see cref="ServiceDesk"/> needs to know about the systems around it.</summary>
    public static Dictionary<string, string?> Systems(FakeService erp, FakeReceiver receiver) => new()
    {
        ["Portaqor:Services:erp:Url"] = erp.Url.AbsoluteUri,
        ["Portaqor:Services:erp:Key"] = ErpKey,
        ["Portaqor:Services:erp:AllowedNetworks:0"] = "127.0.0.0/8",
        ["Portaqor:Callers:dataverse:KeyHashes:0"] = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(DataverseKey)))}",
        ["Portaqor:Callers:erp:Secrets:0"] = Secret,
        ["Portaqor:WebhookEndpoints:erp:Url"] = new Uri(receiver.Url, "/hook").AbsoluteUri,
        ["Portaqor:WebhookEndpoints:erp:Types:0"] = "case.changed",
        ["Portaqor:WebhookEndpoints:erp:Secrets:0"] = Secret,
        ["Portaqor:WebhookEndpoints:erp:AllowedNetworks:0"] = "127.0.0.0/8",
    };

    private static void Register(PortaqorBuilder p)
    {
        ServiceDesk.Register(p, "customers");
        p.AddAdmin();
    }

    private ProductOptions Options(DeskOptions options) => new()
    {
        Database = options.Database,
        IsTokenServiceAway = options.IsTokenServiceAway,
        Sites = [.. _portals.Select(entry => new ProductSite(entry.Key, entry.Key == "shop" ? Other : Dataverse, entry.Value.Website, entry.Value.Portal))],
        Settings = new Dictionary<string, string?>(options.Register is null ? Systems(Erp, Receiver) : [])
        {
            ["Portaqor:Admin:PublicUrl"] = StaffSite.PublicUrl.AbsoluteUri,
            ["Portaqor:Admin:TenantId"] = _identity.TenantId.ToString("D"),
            ["Portaqor:Admin:ClientId"] = FakeIdentityProvider.ClientId,
            ["Portaqor:Admin:ClientSecret"] = FakeIdentityProvider.ClientSecret,
            ["Portaqor:Admin:Authority"] = _identity.Authority,
        }.Concat(options.Settings.Where(setting => setting.Key != "Test:Database")).GroupBy(setting => setting.Key).ToDictionary(group => group.Key, group => group.Last().Value),
        Services = services =>
        {
            // The rules of a running job are asked every second and not every 30.
            services.AddSingleton(new EngineTimes { CheckAccessEvery = TimeSpan.FromSeconds(1) });
            if (options.Faster > 1) services.AddSingleton<TimeProvider>(new FastTime(options.Faster));
        },
    };

    private async Task PrepareAsync(DeskOptions options)
    {
        _owned.Add(Dataverse = await new FakeDataverse("main").StartAsync());
        _owned.Add(Erp = await FakeService.StartAsync());
        Erp.ApiKey = ("x-api-key", ErpKey);
        _owned.Add(Receiver = await FakeReceiver.StartAsync());
        _owned.Add(_identity = await FakeIdentityProvider.StartAsync());
        AddTables(Dataverse);
        AddRows();
        Dataverse.User(Staff.Name, Staff.ObjectId, Dataverse.AddRole("Portaqor Admin", Configuration.AdminSettings.AdminRole));
        await AddPortalAsync("customers", Dataverse);
        _portals["customers"].Website.Assign(Ada, _portals["customers"].Roles["Case Manager"], _portals["customers"].Roles["Order Desk"])
            .Assign(Bram, _portals["customers"].Roles["Case Reader"], _portals["customers"].Roles["Order Approver"]);
        if (!options.HasMorePortals) return;

        await AddPortalAsync("partners", Dataverse);
        _owned.Add(Other = await new FakeDataverse("other").StartAsync());
        AddTables(Other);
        Other.Add("contact", Ada, new { fullname = "Tove Winther" });
        Other.Add("smp_case", OfAda, new { smp_title = "Case of somebody else", smp_number = "C-1001" });
        Other.Add("smp_case", Case(103), new { smp_title = "Case of the twin", smp_number = "C-1103", smp_contactid = Ada });
        await AddPortalAsync("shop", Other);
    }

    private static void AddTables(FakeDataverse d)
    {
        (int, string)[] status = [(192350000, "Open"), (192350001, "Shipped"), (192350002, "Closed")];
        d.Table("smp_Case", t => t.Text("smp_Number", 20).Memo("smp_Description").Text("smp_Postcode", 12).Memo("smp_InternalNote")
            .Lookup("smp_ContactId", "contact", "smp_contact_smp_case").Lookup("smp_AccountId", "account", "smp_account_smp_case")
            .Lookup("smp_RequestedById", "contact", "smp_contact_smp_case_requestedby").Lookup("smp_LastChangedById", "contact", "smp_contact_smp_case_lastchangedby")
            .Key("smp_CaseNumberKey", "smp_number").Notes("smp_case_Annotations"), name: "smp_Title");
        d.Table("smp_Tag", _ => { }, name: "smp_Name");
        d.ManyToMany("smp_case_smp_tag", "smp_case", "smp_tag");
        d.Table("smp_Comment", t => t.Memo("smp_Text").Lookup("smp_CaseId", "smp_case", "smp_case_smp_comment", onDelete: OnDelete.Cascade).Lookup("smp_ContactId", "contact", "smp_contact_smp_comment"), name: "smp_Name");
        d.Table("smp_Order", t => t.Choice("smp_Status", status).Decimal("smp_Total").DateTime("smp_ShippedOn").Lookup("smp_AccountId", "account", "smp_account_smp_order")
            .Key("smp_OrderNumberKey", "smp_number").ChangeTracking(), name: "smp_Number");
    }

    private void AddRows()
    {
        Dataverse.Add("account", North, new { name = "Fernhollow North" });
        Dataverse.Add("account", South, new { name = "Fernhollow South" });
        foreach (var (id, name, account) in new[] { (Ada, "Ada Lindqvist", North), (Bram, "Bram Okafor", North), (Cleo, "Cleo Marchetti", South) })
            Dataverse.Add("contact", id, new { fullname = name, parentcustomerid = new Reference("account", account) });
        Dataverse.Update("account", North, new { primarycontactid = Ada });
        foreach (var (id, number, title, contact, account) in new[]
        {
            (OfAda, 1, "Pump does not start", Ada, North), (OfBram, 2, "Leaking valve", Bram, North), (OfCleo, 4, "Broken window", Cleo, South),
        })
        {
            Dataverse.Add("smp_case", id, new
            {
                smp_title = title, smp_number = $"C-{1000 + number}", smp_postcode = $"90{100 + number}", smp_internalnote = "INTERNAL", smp_contactid = contact, smp_accountid = account,
            });
        }

        Dataverse.Add("smp_order", FirstOrder, new { smp_number = "SO-1001", smp_status = (int)OrderStatus.Open, smp_total = 120.5m, smp_accountid = North });
    }

    /// <summary>The roles and permissions of the portal <c>customers</c> in the sample.</summary>
    private async Task AddPortalAsync(string name, FakeDataverse dataverse)
    {
        var portal = await new FakePortal(clientId: $"client-{name}", issuer: $"{name}.example.test").StartAsync();
        _owned.Add(portal);
        var site = dataverse.Site(name, DataModel.Standard);
        Dictionary<string, Guid> roles = RoleNames.ToDictionary(role => role, role => site.Role(role));
        Guid[] everyone = [site.AuthenticatedUsers], managers = [roles["Case Manager"]];
        // Append To for the row that gets the link, which is the comment.
        const Rights Conversation = Rights.Read | Rights.Create | Rights.Append | Rights.AppendTo;
        site.Permission("Own contact", "contact", Scope.Self, Rights.Read | Rights.Write | Rights.Append | Rights.AppendTo, everyone);
        var own = site.Permission("Own cases", "smp_case", Scope.Contact, Rights.All & ~Rights.Delete, everyone, "smp_contact_smp_case");
        site.Permission("Notes on own cases", "annotation", Scope.Parent, Rights.All & ~Rights.Append, everyone, "smp_case_Annotations", own);
        site.Permission("Comments on own cases", "smp_comment", Scope.Parent, Conversation, everyone, "smp_case_smp_comment", own);
        var account = site.Permission("Account cases read", "smp_case", Scope.Account, Rights.Read, [roles["Case Reader"], .. managers], "smp_account_smp_case");
        site.Permission("Account cases manage", "smp_case", Scope.Account, Rights.All & ~Rights.Read, managers, "smp_account_smp_case");
        site.Permission("Comments on account cases", "smp_comment", Scope.Parent, Conversation, managers, "smp_case_smp_comment", account);
        site.Permission("Primary accounts", "account", Scope.Contact, Rights.Read | Rights.Append | Rights.AppendTo, managers, "account_primary_contact");
        site.Permission("Tags", "smp_tag", Scope.Global, Rights.Read | Rights.Append, everyone);
        site.Permission("Orders of my account", "smp_order", Scope.Account, Rights.All & ~Rights.Delete, [roles["Order Desk"]], "smp_account_smp_order");
        site.Permission("Orders to approve", "smp_order", Scope.Account, Rights.Read, [roles["Order Approver"]], "smp_account_smp_order");
        _portals.Add(name, (portal, site, roles));
    }

    public Task<PageAnswer> SendAsync(Guid? contact, string path, object input, string? key, (string, byte[])? file, string site, Uri host)
    {
        var portal = _portals[site].Portal;
        return new PageCall(host, site, portal.Url, contact is { } id ? portal.Token(id) : null, path, input) { Key = key, File = file }.SendAsync();
    }
}
