using System.Net.Http.Headers;
using Npgsql;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>
/// Instances of <c>LiveHost</c> as processes of their own on one database, behind a proxy without sticky sessions, with a fake Dataverse and a
/// fake portal. An instance can be killed, stopped or frozen without any part of it noticing.
/// </summary>
internal sealed class LiveCluster : IAsyncDisposable
{
    public const string Room = "r1";

    /// <summary>What a page follows.</summary>
    public static readonly object[] Scopes = [new { name = "room", key = Room }];

    private readonly string _folder = Directory.CreateTempSubdirectory("pq-tests-").FullName;
    private readonly List<ProductProcess> _hosts = [];
    private readonly Dictionary<string, string?> _settings = [];
    private FakeDataverse _dataverse = null!;

    public NpgsqlDataSource Database { get; private set; } = null!;

    public string ConnectionString { get; private set; } = "";

    public FakePortal Portal { get; private set; } = null!;

    public SwitchProxy Proxy { get; private set; } = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>No instance runs yet.</summary>
    /// <param name="postgres">The server of the tests.</param>
    /// <param name="settings">For every instance.</param>
    public static async Task<LiveCluster> StartAsync(PostgresFixture postgres, Dictionary<string, string?>? settings = null)
    {
        const string Site = "Portaqor:Sites:customers";
        var cluster = new LiveCluster
        {
            ConnectionString = await Schema.CreateDatabaseAsync(postgres),
            _dataverse = await new FakeDataverse("main").StartAsync(),
            Portal = await new FakePortal().StartAsync(),
        };
        cluster.Database = NpgsqlDataSource.Create(cluster.ConnectionString);
        cluster.Proxy = await SwitchProxy.StartAsync(new Uri("http://127.0.0.1:9"));
        cluster.Proxy.Targets = [];
        var dataverse = cluster._dataverse;
        var site = dataverse.Site("customers", DataModel.Standard);
        var role = dataverse.AddRole("Portaqor").Grant(Rights.All, [.. dataverse.Tables.Keys]).GrantServiceUser();
        dataverse.Application("pages", role);
        dataverse.Application("jobs", role);
        File.WriteAllText(Path.Combine(cluster._folder, "customers.pem"), cluster.Portal.Key.CertificatePem());
        foreach (var (key, value) in new Dictionary<string, string?>
        {
            ["ConnectionStrings:Portaqor"] = cluster.ConnectionString,
            ["Portaqor:Proxy:None"] = "true",
            ["Portaqor:Environments:main:Url"] = dataverse.Url.GetLeftPart(UriPartial.Authority),
            ["Portaqor:Environments:main:Primary"] = "true",
            ["Portaqor:Limits:PerMinute"] = "1000000",
            [$"{Site}:Environment"] = "main",
            [$"{Site}:WebsiteId"] = site.WebsiteId.ToString("D"),
            [$"{Site}:PermissionModel"] = "Standard",
            [$"{Site}:Issuer"] = cluster.Portal.Issuer,
            [$"{Site}:Origin"] = cluster.Portal.Url.GetLeftPart(UriPartial.Authority),
            [$"{Site}:ClientId"] = cluster.Portal.ClientId,
            [$"{Site}:PublicKeys:0"] = Path.Combine(cluster._folder, "customers.pem"),
            ["LiveHost:PagesToken"] = dataverse.Token("pages"),
            ["LiveHost:JobsToken"] = dataverse.Token("jobs"),
        })
        {
            cluster._settings[key] = value;
        }

        foreach (var (key, value) in settings ?? []) cluster._settings[key] = value;
        return cluster;
    }

    public Guid AddContact() => _dataverse.Add("contact", new { firstname = "Ada", lastname = "Example" });

    /// <summary>A new instance. It gets calls of the proxy only after <see cref="Balance"/>.</summary>
    public async Task<ProductProcess> StartHostAsync(Dictionary<string, string?>? settings = null)
    {
        var all = new Dictionary<string, string?>(_settings);
        foreach (var (key, value) in settings ?? []) all[key] = value;
        // …/bin/Debug/net11.0: the host is built next to the tests with the same configuration.
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var host = await ProductProcess.StartAsync(
            Repository.PathOf("tests", "Portaqor.IntegrationTests", "Echo", "LiveHost", "bin", output.Parent!.Name, output.Name, "Portaqor.LiveHost.dll"), all);
        _hosts.Add(host);
        // An instance that has just started does not know its position yet and refuses streams.
        using var client = Client(host.Url, AddContact());
        await Eventually.TrueAsync(async () =>
        {
            await using var stream = await PageStream.OpenAsync(client, "customers", new { jobs = Array.Empty<Guid>(), scopes = Array.Empty<object>() });
            return stream.Status == System.Net.HttpStatusCode.OK;
        }, TimeSpan.FromSeconds(30), "a stream of the new instance");
        return host;
    }

    /// <summary>The instances that take turns behind the proxy.</summary>
    public void Balance(params IEnumerable<ProductProcess> hosts) => Proxy.Targets = [.. hosts.Select(host => host.Url)];

    public HttpClient Client(Uri host, Guid contact)
    {
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = host };
        client.DefaultRequestHeaders.Add("Origin", Portal.Url.GetLeftPart(UriPartial.Authority));
        client.DefaultRequestHeaders.Add("Portaqor-Client", "1.0.0");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Portal.Token(contact));
        return client;
    }

    /// <summary>One operation, as a page calls it.</summary>
    public Task<PageAnswer> RunAsync(Uri host, Guid contact, string operation, object input, CancellationToken? aborted = null) =>
        new PageCall(host, "customers", Portal.Url, Portal.Token(contact), $"operations/{operation}", input).SendAsync(aborted ?? Token);

    /// <summary>The same, and it must succeed.</summary>
    public async Task<PageAnswer> DoAsync(Uri host, Guid contact, string operation, object input)
    {
        var answer = await RunAsync(host, contact, operation, input);
        Assert.True(answer.Status == 200, $"{operation}: {answer.Status} {answer.Text}");
        return answer;
    }

    /// <summary>The browser client, which follows the room through the proxy.</summary>
    public LivePage OpenPage(Guid contact) => LivePage.Start(new LivePageSettings(Proxy.Url, "customers", Portal.Url, Portal.ClientId, Portal.SignIn(new PortalContact(contact)))
    {
        Scopes = Scopes,
        StreamAgain = TimeSpan.FromSeconds(2),
    });

    /// <summary>The numbers of the messages that a page got, with repetitions.</summary>
    public static List<int> Numbers(LivePage page) =>
        [.. page.Lines.Where(line => line.StartsWith("""["message","numbered",""", StringComparison.Ordinal)).Select(line => System.Text.Json.JsonElement.Parse(line)[2].GetProperty("number").GetInt32())];

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = Database.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync(Token))!;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts) await host.DisposeAsync();
        await Proxy.DisposeAsync();
        await Database.DisposeAsync();
        await Portal.DisposeAsync();
        await _dataverse.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }
}
