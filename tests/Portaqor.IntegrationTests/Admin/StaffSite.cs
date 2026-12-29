using System.Net;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Admin;
using Portaqor.Configuration;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Admin;

/// <summary>The whole product with the staff page, a fake Dataverse with staff, and a fake identity provider.</summary>
internal sealed class StaffSite : IAsyncDisposable
{
    public static readonly Uri PublicUrl = new("https://staff.example.test/");

    public static readonly Person Ana = new(new("5aff0000-0000-4000-8000-000000000001"), "Ana Admin");
    public static readonly Person Vik = new(new("5aff0000-0000-4000-8000-000000000002"), "Vik Viewer");
    public static readonly Person Nora = new(new("5aff0000-0000-4000-8000-000000000003"), "Nora Nobody");

    private readonly List<StaffBrowser> _browsers = [];
    private readonly FakeDataverse _dataverse;
    private readonly FakePortal _portal;

    private StaffSite(FakeDataverse dataverse, FakePortal portal, FakeIdentityProvider provider, Product product, Uri publicUrl)
    {
        (_dataverse, _portal, Provider, Product, Address) = (dataverse, portal, provider, product, publicUrl);
        Source = NpgsqlDataSource.Create(product.Database);
    }

    public FakeDataverse Dataverse => _dataverse;

    public FakeIdentityProvider Provider { get; }

    public Product Product { get; }

    /// <summary>The public address in the settings.</summary>
    public Uri Address { get; }

    public NpgsqlDataSource Source { get; }

    /// <param name="postgres">The server.</param>
    /// <param name="settings">Added last.</param>
    /// <param name="services">Added last.</param>
    /// <param name="startProvider">Default: plain HTTP on a free port.</param>
    /// <param name="publicUrl">Default: <see cref="PublicUrl"/>.</param>
    /// <param name="database">Null: a new one.</param>
    /// <param name="options">Changes what else is started.</param>
    /// <param name="register">Adds registrations.</param>
    public static async Task<StaffSite> StartAsync(
        PostgresFixture postgres, IReadOnlyDictionary<string, string?>? settings = null, Action<IServiceCollection>? services = null,
        Func<Task<FakeIdentityProvider>>? startProvider = null, Uri? publicUrl = null, string? database = null, Func<ProductOptions, ProductOptions>? options = null,
        Action<PortaqorBuilder>? register = null)
    {
        var dataverse = await new FakeDataverse("main").StartAsync();
        dataverse.Add("contact", StoredWorld.Contact, new { fullname = "Test contact" });
        var (admin, viewer) = (dataverse.AddRole("Portaqor Admin", AdminSettings.AdminRole), dataverse.AddRole("Portaqor Viewer", AdminSettings.ViewerRole));
        dataverse.User(Ana.Name, Ana.ObjectId, admin);
        dataverse.User(Vik.Name, Vik.ObjectId, viewer);
        dataverse.User(Nora.Name, Nora.ObjectId, dataverse.AddRole("Basic User"));
        var portal = await new FakePortal().StartAsync();
        var provider = await (startProvider ?? (() => FakeIdentityProvider.StartAsync()))();
        var all = new Dictionary<string, string?>
        {
            ["Portaqor:Admin:PublicUrl"] = (publicUrl ?? PublicUrl).AbsoluteUri,
            ["Portaqor:Admin:TenantId"] = provider.TenantId.ToString("D"),
            ["Portaqor:Admin:ClientId"] = FakeIdentityProvider.ClientId,
            ["Portaqor:Admin:ClientSecret"] = FakeIdentityProvider.ClientSecret,
            ["Portaqor:Admin:Authority"] = provider.Authority,
            ["Portaqor:Admin:TelemetryUrl"] = "https://telemetry.example.test/trace/{trace}?ref={reference}",
            ["Portaqor:WebhookEndpoints:erp:Url"] = "https://erp.example.test/hooks",
            ["Portaqor:WebhookEndpoints:erp:Types:0"] = "order.changed",
            ["Portaqor:WebhookEndpoints:erp:Secrets"] = "whsec_" + Convert.ToBase64String(new byte[32]),
            ["Portaqor:WebhookEndpoints:crm:Url"] = "https://crm.example.test/hooks",
            ["Portaqor:WebhookEndpoints:crm:Types:0"] = "order.changed",
            ["Portaqor:WebhookEndpoints:crm:Secrets"] = "whsec_" + Convert.ToBase64String(new byte[32]),
            ["Portaqor:Workers:Roles:0"] = "Api",
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>()) all[key] = value;
        var started = new ProductOptions
        {
            Settings = all,
            Sites = [new ProductSite("customers", dataverse, dataverse.Site("customers", DataModel.Standard), portal)],
            Services = services ?? (_ => { }),
            Database = database,
        };
        var product = await Product.StartAsync(postgres, portaqor => { Register(portaqor); register?.Invoke(portaqor); }, options?.Invoke(started) ?? started);
        return new StaffSite(dataverse, portal, provider, product, publicUrl ?? PublicUrl);
    }

    public StaffBrowser Browser(Product? product = null)
    {
        var browser = new StaffBrowser((product ?? Product).Url, Address);
        _browsers.Add(browser);
        return browser;
    }

    /// <summary>A browser whose person has gone through the whole sign-in.</summary>
    public async Task<StaffBrowser> SignInAsync(Person person)
    {
        Provider.Person = person;
        var browser = Browser();
        var (status, address, text) = await browser.OpenAsync("/admin");
        Assert.True(status == HttpStatusCode.OK && address.AbsolutePath == "/admin", $"{status} {address} {text}\n{Product.Logs}");
        return browser;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in _browsers) browser.Dispose();
        await Source.DisposeAsync();
        await Product.DisposeAsync();
        await Provider.DisposeAsync();
        await _portal.DisposeAsync();
        await _dataverse.DisposeAsync();
    }

    internal static void Register(PortaqorBuilder portaqor)
    {
        portaqor.AddAdmin();
        portaqor.Operation<Note, Note>("case.update").WithoutRecord("A sample.").Allow(Rule.SignedIn()).Handle((_, input, _) => Task.FromResult(input));
        portaqor.Operation<Note, Note>("case.archive").WithoutRecord("A sample that no visitor may call.").Allow(Rule.Systems()).Handle((_, input, _) => Task.FromResult(input));
        portaqor.Job<Note, None>("import").WithoutRecord("A sample.").Allow(Rule.Any(Rule.SignedIn(), Rule.Systems())).Resubmittable().Handle((_, _, _) => Task.FromResult(None.Value));
        portaqor.Job<None, None>("profile").OnRecord("contact", _ => StoredWorld.Contact, Privilege.Read).Allow(Rule.SignedIn()).Resubmittable().Handle((_, _, _) => Task.FromResult(None.Value));
        portaqor.Schedule("nightly", "0 2 * * *", "Europe/Berlin").OnSites("customers").Starts("import", new Note("all"));
        portaqor.Webhook<OrderChanged>("order.changed");
    }

    internal sealed record Note(string Text);

    internal sealed record OrderChanged(string Number);
}
