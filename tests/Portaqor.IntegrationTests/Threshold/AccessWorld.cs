using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Reference = Portaqor.TestKit.Reference;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>One portal of an <see cref="AccessWorld"/>.</summary>
/// <param name="Name">Name.</param>
/// <param name="Data">How the portal stores its permissions.</param>
/// <param name="Model">What the settings say.</param>
/// <param name="State">What the portal says in <c>enhancedauthorization</c>. Null: as the settings.</param>
/// <param name="Environment">Name of its Dataverse.</param>
/// <param name="ActAs">What the settings say. Null: nothing, which is the application.</param>
internal sealed record PortalPlan(string Name, DataModel Data = DataModel.Standard, string Model = "Standard", int? State = null, string Environment = "main", string? ActAs = null);

/// <summary>
/// Threshold and Tether of a product that is built and not started, over a fake Dataverse. Only the doorbell between instances and the switches of
/// Scry are stand-ins.
/// </summary>
internal sealed class AccessWorld : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly bool _isShared;

    private AccessWorld(WebApplication app, IReadOnlyDictionary<string, FakeDataverse> environments, IReadOnlyDictionary<string, PowerPagesSite> sites, CollectedLogs logs, Doorbell bell, bool isShared)
    {
        (_app, Environments, Sites, Logs, Bell, _isShared) = (app, environments, sites, logs, bell, isShared);
    }

    public IReadOnlyDictionary<string, FakeDataverse> Environments { get; }

    public FakeDataverse Dataverse => Environments["main"];

    public IReadOnlyDictionary<string, PowerPagesSite> Sites { get; }

    /// <summary>The first portal.</summary>
    public PowerPagesSite Site => Sites.Values.First();

    public CollectedLogs Logs { get; }

    public Doorbell Bell { get; }

    public IServiceProvider Services => _app.Services;

    public IAccessControl Access => Get<IAccessControl>();

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    public EnvironmentRuntime Environment(string name = "main") => Get<SiteRegistry>().FindEnvironment(name)!;

    public SiteRuntime Runtime(string site) => Get<SiteRegistry>().Find(site)!;

    /// <summary>A Dataverse with the invented tables of the tests and both application users.</summary>
    public static async Task<FakeDataverse> DataverseAsync(string name = "main")
    {
        var d = await new FakeDataverse(name).StartAsync();
        d.Table("smp_Region", t => t.Lookup("smp_ParentId", "smp_region", "smp_region_parent", hierarchical: true), name: "smp_Name");
        d.Table("smp_Case", t => t
            .Integer("smp_Priority").Boolean("smp_Urgent").Choice("smp_Kind", (1, "Repair"), (2, "Return")).Decimal("smp_Cost").DateTime("smp_DueAt").DateOnly("smp_VisitOn").Text("smp_Note")
            .Text("smp_CreatedFor").Lookup("smp_RequestedBy", "contact", "smp_contact_requested")
            .Lookup("smp_AccountId", "account", "smp_account_smp_case").Lookup("smp_ContactId", "contact", "smp_contact_smp_case").Lookup("smp_RegionId", "smp_region", "smp_region_smp_case")
            .Lookup("smp_ParentCaseId", "smp_case", "smp_case_parent")
            .Lookup("smp_CustomerId", "account", "smp_case_customer_account", "smp_CustomerId_account").Lookup("smp_CustomerId", "contact", "smp_case_customer_contact", "smp_CustomerId_contact")
            .Notes(), name: "smp_Title");
        d.Table("smp_Task", t => t.Lookup("smp_CaseId", "smp_case", "smp_case_smp_task").Lookup("smp_ContactId", "contact", "smp_contact_smp_task").Boolean("smp_Done"), name: "smp_Name");
        d.Table("smp_Step", t => t.Lookup("smp_TaskId", "smp_task", "smp_task_smp_step", onDelete: OnDelete.Cascade), name: "smp_Name");
        d.Table("smp_Tag", t => t.Lookup("smp_RegionId", "smp_region", "smp_region_smp_tag"), name: "smp_Name");
        d.Table("smp_Access", t => t.Lookup("smp_ContactId", "contact", "smp_contact_smp_access").Lookup("smp_AccountId", "account", "smp_account_smp_access").Lookup("smp_RegionId", "smp_region", "smp_region_smp_access")
            .Choice("smp_Role", (1, "Viewer"), (2, "Manager")).DateTime("smp_ValidFrom").DateTime("smp_ValidUntil").DateOnly("smp_LastDay"), name: "smp_Name");
        d.ManyToMany("smp_case_tag", "smp_case", "smp_tag");
        d.ManyToMany("smp_case_contact", "smp_case", "contact");
        d.ManyToMany("smp_case_case", "smp_case", "smp_case");
        return d;
    }

    /// <param name="register">Operations, jobs and scopes of the test.</param>
    /// <param name="portals">Default: one portal with the standard data model.</param>
    /// <param name="settings">Added to the settings, such as access paths.</param>
    /// <param name="time">Null: the real clock.</param>
    /// <param name="like">Another instance of the same service: the same Dataverse and portals, joined by the doorbell.</param>
    /// <param name="services">Replaces more services.</param>
    /// <param name="prepare">Adds tables before the portals read them.</param>
    public static async Task<AccessWorld> StartAsync(
        Action<PortaqorBuilder>? register = null, PortalPlan[]? portals = null, Dictionary<string, string?>? settings = null, TimeProvider? time = null, AccessWorld? like = null,
        Action<IServiceCollection>? services = null, Action<FakeDataverse>? prepare = null)
    {
        portals ??= [new PortalPlan("customers")];
        var environments = new Dictionary<string, FakeDataverse>();
        var sites = new Dictionary<string, PowerPagesSite>();
        var all = new Dictionary<string, string?> { ["ConnectionStrings:Portaqor"] = "Host=localhost", ["Portaqor:Proxy:None"] = "true" };
        foreach (var name in portals.Select(portal => portal.Environment).Distinct())
        {
            var dataverse = like is null ? await DataverseAsync(name) : like.Environments[name];
            if (time is not null) dataverse.Time = time;
            if (like is null) prepare?.Invoke(dataverse);
            environments.Add(name, dataverse);
            all[$"Portaqor:Environments:{name}:Url"] = dataverse.Url.GetLeftPart(UriPartial.Authority);
            all[$"Portaqor:Environments:{name}:Primary"] = name == portals[0].Environment ? "true" : "false";
        }

        foreach (var portal in portals)
        {
            var website = like is null ? environments[portal.Environment].Site(portal.Name, portal.Data, enhancedAuthorization: portal.State ?? (portal.Model == "Enhanced" ? 3 : 0)) : like.Sites[portal.Name];
            sites.Add(portal.Name, website);
            var path = $"Portaqor:Sites:{portal.Name}";
            all[$"{path}:Environment"] = portal.Environment;
            all[$"{path}:WebsiteId"] = website.WebsiteId.ToString("D");
            all[$"{path}:PermissionModel"] = portal.Model;
            if (portal.ActAs is not null) all[$"{path}:ActAs"] = portal.ActAs;
            all[$"{path}:Issuer"] = $"{portal.Name}.example.com";
            all[$"{path}:Origin"] = $"https://{portal.Name}.example.com";
            all[$"{path}:ClientId"] = "pages";
            all[$"{path}:PublicKeys:0"] = $"{portal.Name}.pem";
        }

        if (like is null)
        {
            foreach (var dataverse in environments.Values)
            {
                var role = dataverse.AddRole("Portaqor").Grant(Rights.All, [.. dataverse.Tables.Keys]).GrantServiceUser();
                // As a service does only where a site acts as the users of its contacts.
                if (portals.Any(portal => portal.ActAs == "PortalUser")) role.GrantActForContacts();
                dataverse.Application("pages", role);
                dataverse.Application("jobs", role);
            }
        }

        foreach (var (key, value) in settings ?? []) all[key] = value;
        return Build(
            all, (environment, application, _) => Task.FromResult(new DataverseToken(environments[environment].Token(application), DateTimeOffset.MaxValue)), register, services, time, new Doorbell(like?.Bell), environments, sites, like is not null);
    }

    /// <summary>The same over the simulated environment, which is another program with its own idea of Power Pages.</summary>
    /// <remarks><c>application</c>: the identity that signs in for pages.</remarks>
    public static AccessWorld Over(MirageEnvironment mirage, Action<PortaqorBuilder>? register = null, Dictionary<string, string?>? settings = null, string application = "pages")
    {
        // No key is read, because nobody signs in here.
        var all = new MirageSites(mirage, [.. mirage.Main.Portals.Keys]).Settings("missing");
        (all["ConnectionStrings:Portaqor"], all["Portaqor:Proxy:None"]) = ("Host=localhost", "true");
        foreach (var (key, value) in settings ?? []) all[key] = value;
        return Build(all, async (_, name, token) => new DataverseToken(await mirage.ApplicationTokenAsync(name == "pages" ? application : name, cancellationToken: token), DateTimeOffset.UtcNow.AddMinutes(30)), register, null, null, new Doorbell(null), new Dictionary<string, FakeDataverse>(), new Dictionary<string, PowerPagesSite>(), isShared: false);
    }

    private static AccessWorld Build(
        Dictionary<string, string?> settings, Func<string, string, CancellationToken, Task<DataverseToken>> token, Action<PortaqorBuilder>? register, Action<IServiceCollection>? services, TimeProvider? time, Doorbell bell,
        Dictionary<string, FakeDataverse> environments, Dictionary<string, PowerPagesSite> sites, bool isShared)
    {
        var logs = new CollectedLogs();
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Configuration.AddInMemoryCollection(settings);
        builder.WebHost.UseKestrel();
        builder.Services.AddRouting();
        builder.Logging.SetMinimumLevel(LogLevel.Debug).AddProvider(logs);
        builder.AddPortaqor(p =>
        {
            p.DataverseToken((request, cancellationToken) => token(request.Environment, request.Purpose is DataversePurpose.Pages ? "pages" : "jobs", cancellationToken));
            register?.Invoke(p);
        });
        builder.Services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
        builder.Services.AddSingleton<IChangeSignal>(bell);
        builder.Services.AddSingleton<Scry.IRedactor, PlainRedactor>();
        builder.Services.AddSingleton<Scry.ILogSwitches, NoSwitches>();
        if (time is not null) builder.Services.AddSingleton(time);
        services?.Invoke(builder.Services);
        var world = new AccessWorld(builder.Build(), environments, sites, logs, bell, isShared);
        world.Get<PortaqorModel>().Require();
        return world;
    }

    /// <summary>The startup check of Threshold.</summary>
    public async Task<StartupReport> CheckAsync(string environment = "main")
    {
        var report = new StartupReport();
        await Services.GetServices<IEnvironmentCheck>().OfType<PermissionCheck>().Single().CheckAsync(report, Environment(environment), Token);
        return report;
    }

    /// <summary>Runs the background refresh as in a service whose start has succeeded. Dispose the world to end it.</summary>
    public async Task RefreshAsync()
    {
        Get<StartupState>().Complete([]);
        await Services.GetServices<IHostedService>().OfType<FactRefresher>().Single().StartAsync(Token);
    }

    public CallState Call(string? registration = null, Guid? contact = null, object? input = null, string? site = null, CallKind kind = CallKind.Operation, Originator? originator = null)
    {
        var registrations = Get<Registrations>();
        CallDefinition? definition = registration is null ? null
            : registrations.Operations.TryGetValue(registration, out var found) ? found
            : registrations.Jobs[registration];
        var call = Get<CallFactory>().Create(new CallStart
        {
            Kind = kind,
            Name = definition?.Label ?? "test",
            Site = Runtime(site ?? Sites.Keys.First()),
            Originator = originator ?? (contact is { } id ? new Originator(OriginatorKind.Contact, id) : new Originator(OriginatorKind.Visitor)),
            VisitorKeyHash = contact is null && originator is null ? [1, 2, 3] : null,
            Reference = "TEST-REFERENCE",
            Services = Services,
            Definition = definition,
        });
        call.Input = input;
        return call;
    }

    /// <summary>The decision that starts an operation, taken over when it allows.</summary>
    public async Task<(CallState Call, Decision Decision)> DecideAsync(string registration, Guid? contact, object input, string? site = null, TimeSpan? maxAge = null, Originator? originator = null)
    {
        var call = Call(registration, contact, input, site, originator: originator);
        var request = AccessRequest.For(call, call.Definition!, input);
        if (maxAge is { } age) request = request with { MaxAge = age };
        var decision = await Access.DecideAsync(request, Token);
        if (decision.IsAllowed) call.Allow(decision);
        return (call, decision);
    }

    public async Task<bool> IsAllowedAsync(string registration, Guid? contact, object input, string? site = null) => (await DecideAsync(registration, contact, input, site)).Decision.IsAllowed;

    /// <summary>A person with an account.</summary>
    public Guid Contact(Guid? account = null, string? site = null, params Guid[] roles)
    {
        var contact = Dataverse.Add("contact", new { firstname = "Ada", lastname = "Example", parentcustomerid = account is { } id ? new Reference("account", id) : (Reference?)null });
        (site is null ? Site : Sites[site]).Assign(contact, roles);
        return contact;
    }

    public static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var refresher in Services.GetServices<IHostedService>().OfType<FactRefresher>()) await refresher.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
        if (!_isShared)
        {
            foreach (var dataverse in Environments.Values) await dataverse.DisposeAsync();
        }

        Leaks.AssertNone("log", Logs.ToString(), []);
    }

    private sealed class PlainRedactor : Scry.IRedactor
    {
        public string Redact(string text) => text;

        public string Describe(Exception exception) => $"{exception.GetType().Name}: {exception.Message}";
    }

    private sealed class NoSwitches : Scry.ILogSwitches
    {
        public bool IsDetailed(CallState call) => false;

        public void Add(UnitOfWork work, Scry.LogSwitch entry) => throw new NotSupportedException();

        public void End(UnitOfWork work, Guid id) => throw new NotSupportedException();
    }
}

/// <summary>Hints between instances of one test, without a database.</summary>
internal sealed class Doorbell(Doorbell? other) : IChangeSignal
{
    private readonly List<Doorbell> _all = other?._all ?? [];
    private readonly List<(string Prefix, Action<string> Receive, Action? Connected)> _listeners = [];

    /// <summary>What was rung here.</summary>
    public List<string> Rung { get; } = [];

    /// <summary>False: hints are lost, as while PostgreSQL is away.</summary>
    public bool Works { get; set; } = true;

    public void Ring(string hint)
    {
        lock (_all)
        {
            Rung.Add(hint);
            if (!Works) return;
            foreach (var (prefix, receive, _) in _all.SelectMany(bell => bell._listeners).Where(listener => hint.StartsWith(listener.Prefix, StringComparison.Ordinal)).ToList()) receive(hint[prefix.Length..]);
        }
    }

    public IDisposable Subscribe(string prefix, Action<string> receive, Action? connected = null)
    {
        lock (_all)
        {
            if (!_all.Contains(this)) _all.Add(this);
            _listeners.Add((prefix, receive, connected));
        }

        connected?.Invoke();
        return new End();
    }

    /// <summary>The listener was away and is back.</summary>
    public void Reconnect()
    {
        foreach (var (_, _, connected) in _listeners) connected?.Invoke();
    }

    private sealed class End : IDisposable
    {
        public void Dispose() { }
    }
}
