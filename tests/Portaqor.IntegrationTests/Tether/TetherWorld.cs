using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Tether;

/// <summary>
/// The module Tether of a product that is built and not started, so there is no database. The environment <c>main</c> is a fake Dataverse with the
/// sites <c>customers</c> and <c>partners</c>. Its two application users are <c>pages</c> and <c>jobs</c>.
/// </summary>
internal sealed class TetherWorld : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly bool _ownsDataverse;

    private TetherWorld(WebApplication app, FakeDataverse dataverse, bool ownsDataverse, CollectedLogs logs, FakeAccess access)
    {
        _app = app;
        _ownsDataverse = ownsDataverse;
        Dataverse = dataverse;
        Logs = logs;
        Access = access;
    }

    public FakeDataverse Dataverse { get; }

    public CollectedLogs Logs { get; }

    public FakeAccess Access { get; }

    public int TokenRequests { get; private set; }

    public IServiceProvider Services => _app.Services;

    public IDataverseConnection Connection => Get<IDataverseConnection>();

    public IApplicationConnection Application => Get<IApplicationConnection>();

    public ITableCatalog Catalog => Get<ITableCatalog>();

    public IDataverseFactory Factory => Get<IDataverseFactory>();

    public EnvironmentRuntime Environment => Get<SiteRegistry>().Primary;

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    /// <summary>A Dataverse with the invented tables of the tests, and both application users.</summary>
    public static async Task<FakeDataverse> DataverseAsync()
    {
        var dataverse = await new FakeDataverse("main").StartAsync();
        dataverse.Table("smp_Region", t => t.Text("smp_Code").Lookup("smp_ParentId", "smp_region", "smp_region_parent", hierarchical: true), name: "smp_Name");
        dataverse.Table("smp_Tag", t => t.Text("smp_Color"), name: "smp_Name");
        dataverse.Table("smp_Case", t => t
            .Text("smp_Number").Memo("smp_Description").Integer("smp_Priority").Decimal("smp_Cost").Boolean("smp_Urgent").Choice("smp_Kind", (1, "Repair"), (2, "Return"))
            .Choices("smp_Channels", (1, "Phone"), (2, "Mail"), (3, "Web")).DateTime("smp_DueAt").DateOnly("smp_BoughtOn").Text("smp_Secret")
            .Lookup("smp_AccountId", "account", "smp_account_smp_case").Lookup("smp_RegionId", "smp_region", "smp_region_smp_case")
            
            .Lookup("smp_CustomerId", "account", "smp_case_customer_account", "smp_CustomerId_account").Lookup("smp_CustomerId", "contact", "smp_case_customer_contact", "smp_CustomerId_contact")
            .Key("smp_NumberKey", "smp_number"), name: "smp_Title");
        dataverse.Table("smp_Task", t => t.Lookup("smp_CaseId", "smp_case", "smp_case_smp_task", onDelete: OnDelete.Cascade).Text("smp_Note"), name: "smp_Name");
        dataverse.ManyToMany("smp_case_tag", "smp_case", "smp_tag");
        var role = dataverse.AddRole("Portaqor").Grant(Rights.All, [.. dataverse.Tables.Keys]).GrantServiceUser();
        dataverse.Application("pages", role);
        dataverse.Application("jobs", role);
        return dataverse;
    }

    public static async Task<TetherWorld> StartAsync(
        Action<PortaqorBuilder>? register = null, FakeDataverse? dataverse = null, TimeProvider? time = null, Dictionary<string, string?>? settings = null,
        Func<DataverseTokenRequest, CancellationToken, Task<DataverseToken>>? token = null, string environmentName = "Production", Action<IServiceCollection>? services = null)
    {
        var owns = dataverse is null;
        dataverse ??= await DataverseAsync();
        var all = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Portaqor"] = "Host=localhost",
            ["Portaqor:Environments:main:Url"] = dataverse.Url.GetLeftPart(UriPartial.Authority),
            ["Portaqor:Environments:main:Primary"] = "true",
            ["Portaqor:Proxy:None"] = "true",
        };
        foreach (var (name, model) in new[] { ("customers", "Standard"), ("partners", "Enhanced") })
        {
            var path = $"Portaqor:Sites:{name}";
            all[$"{path}:Environment"] = "main";
            all[$"{path}:WebsiteId"] = Guid.NewGuid().ToString("D");
            all[$"{path}:PermissionModel"] = model;
            all[$"{path}:Issuer"] = $"{name}.example.com";
            all[$"{path}:Origin"] = $"https://{name}.example.com";
            all[$"{path}:ClientId"] = "pages";
            all[$"{path}:PublicKeys:0"] = $"{name}.pem";
        }

        foreach (var (key, value) in settings ?? []) all[key] = value;
        var logs = new CollectedLogs();
        var access = new FakeAccess();
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = environmentName });
        builder.Configuration.AddInMemoryCollection(all);
        // Never started. The host only wants to know a server.
        builder.WebHost.UseKestrel();
        builder.Services.AddRouting();
        builder.Logging.SetMinimumLevel(LogLevel.Debug).AddProvider(logs);
        TetherWorld? world = null;
        token ??= (request, _) =>
        {
            world!.TokenRequests++;
            return Task.FromResult(new DataverseToken(dataverse.Token(request.Purpose is DataversePurpose.Pages ? "pages" : "jobs"), DateTimeOffset.UtcNow.AddDays(3)));
        };
        builder.AddPortaqor(p =>
        {
            p.DataverseToken(token);
            register?.Invoke(p);
        });
        builder.Services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
        builder.Services.AddSingleton<IAccessControl>(access);
        builder.Services.AddSingleton<Scry.IRedactor, PlainRedactor>();
        builder.Services.AddSingleton<Scry.ILogSwitches>(access);
        if (time is not null) builder.Services.AddSingleton(time);
        services?.Invoke(builder.Services);
        world = new TetherWorld(builder.Build(), dataverse, owns, logs, access);
        // A mistake of the test itself shows here and not as another error later.
        world.Get<Hosting.PortaqorModel>().Require();
        return world;
    }

    /// <summary>A call of a registration, or without one.</summary>
    public CallState Call(
        string? operation = null, CallKind kind = CallKind.Operation, Guid? contact = null, string site = "customers", object? input = null, bool isPublic = false, bool readOnly = false)
    {
        var registrations = Get<Registrations>();
        CallDefinition? definition = operation is null ? null
            : registrations.Operations.TryGetValue(operation, out var found) ? found
            : registrations.Jobs[operation];
        var call = Get<CallFactory>().Create(new CallStart
        {
            Kind = kind,
            Name = operation is null ? "operation test" : $"operation {operation}",
            Site = Get<SiteRegistry>().Find(site)!,
            Originator = isPublic ? new Originator(OriginatorKind.Visitor) : new Originator(OriginatorKind.Contact, contact ?? Contact),
            VisitorKeyHash = isPublic ? [1, 2, 3] : null,
            Reference = "TEST-REFERENCE",
            Services = Services,
            Definition = definition,
            ReadOnly = readOnly,
        });
        call.Input = input;
        return call;
    }

    public static Guid Contact { get; } = Guid.Parse("10000000-0000-0000-0000-0000000000aa");

    /// <summary>A query from a text that a test puts together.</summary>
    public static FetchQuery Parse(string text)
    {
        var xml = new FetchXml(text.Length, 0);
        xml.AppendLiteral(text);
        return FetchQuery.Parse(xml);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        if (_ownsDataverse) await Dataverse.DisposeAsync();
        Leaks.AssertNone("log", Logs.ToString(), []);
    }

    private sealed class PlainRedactor : Scry.IRedactor
    {
        public string Redact(string text) => text;

        public string Describe(Exception exception) => exception.GetType().Name;
    }
}

/// <summary>
/// Allows what a test tells it to. The real checks belong to Threshold; here it only matters that Tether asks for them, uses their answer and reports
/// every write.
/// </summary>
internal sealed class FakeAccess : IAccessControl, Scry.ILogSwitches
{
    public Task<bool> MayCreateAsync(CallState call, string table, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken) => throw new NotSupportedException();

    private readonly Lock _lock = new();
    private readonly List<(string Table, Guid? Id, string? Names)> _changes = [];

    /// <summary>What every check gives.</summary>
    public RowAccess Access { get; set; } = new RowAccess.Application(RowPredicate.Everything);

    /// <summary>Set to refuse the checks of writes.</summary>
    public Func<object, bool> Allows { get; set; } = _ => true;

    public List<string> Checks { get; } = [];

    public bool IsDetailedOn { get; set; }

    public IReadOnlyList<(string Table, Guid? Id, string? Names)> Changes
    {
        get
        {
            lock (_lock) return [.. _changes];
        }
    }

    public Task<Decision> DecideAsync(AccessRequest request, CancellationToken cancellationToken)
    {
        lock (_lock) Checks.Add("decide");
        return Task.FromResult(Decision.Allowed(new AuthorizationInfo("test", []), Access));
    }

    public Task<CheckedUpdate> CheckUpdateAsync(CallState call, DataRules rules, CheckedRow row, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
    {
        Ask("update", row);
        return Task.FromResult(new CheckedUpdate(row, values));
    }

    public Task<IReadOnlyList<CreateAnswer>> CheckCreatesAsync(CallState call, DataRules rules, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken)
    {
        lock (_lock) Checks.Add("create");
        return Task.FromResult<IReadOnlyList<CreateAnswer>>([.. rows.Select(row => Allows(row)
            ? new CreateAnswer(new CheckedCreate(rules.Table!, Guid.CreateVersion7(), row, Access), null)
            : new CreateAnswer(null, new PortaqorException(ErrorCode.Denied, "test")))]);
    }

    public Task<CheckedRow> CheckDeleteAsync(CallState call, DataRules rules, CheckedRow row, CancellationToken cancellationToken)
    {
        Ask("delete", row);
        return Task.FromResult(row);
    }

    public Task<CheckedLink> CheckLinkAsync(CallState call, DataRules rules, CheckedRow row, string relationship, Guid otherId, CancellationToken cancellationToken)
    {
        Ask("link", row);
        return Task.FromResult(new CheckedLink(row, relationship, new RowReference(rules.Links.Single(link => link.Name == relationship).Table, otherId)));
    }

    public Task<IReadOnlyList<ScopeAnswer>> DecideScopesAsync(
        CallState call, IReadOnlyList<(ScopeDefinition Scope, ScopeKey Key)> scopes, TimeSpan maxAge, string?[]? reasons, CancellationToken cancellationToken) => throw new NotSupportedException();

    public void AccessChanged(EnvironmentRuntime environment, string table, Guid? id, IReadOnlyCollection<string>? names)
    {
        lock (_lock) _changes.Add((table, id, names is null ? null : string.Join(',', names.Order(StringComparer.Ordinal))));
    }

    public Task<IReadOnlyList<string>> ExplainAsync(AccessRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task CheckStampAsync(CallState call, DataRules rules, string table, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<IReadOnlyList<string>> ExplainOperationAsync(AccessRequest request, AccessRequest? notes, string notAsked, string? updates, CancellationToken cancellationToken) => throw new NotSupportedException();

    public bool IsDetailed(CallState call) => IsDetailedOn;

    public void Add(UnitOfWork work, Scry.LogSwitch entry) => throw new NotSupportedException();

    public void End(UnitOfWork work, Guid id) => throw new NotSupportedException();

    private void Ask(string what, object about)
    {
        lock (_lock) Checks.Add(what);
        if (!Allows(about)) throw new PortaqorException(ErrorCode.Denied, "test");
    }
}
