using Portaqor.IntegrationTests.Logs;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Storage;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests;

/// <summary>
/// The whole product in this process: real HTTP on a free port, PostgreSQL, a fake Dataverse and fake portals.
/// <code>
/// await using var product = await Product.StartAsync(postgres, p => p.Operation("ping")...);        // one site, "customers"
/// using var client = product.Client(contact);                                                      // token, origin and client header are set
/// await using var second = await product.StartAnotherAsync();                                      // same database, sites and registrations
/// </code>
/// Options: <see cref="ProductOptions.Settings"/> adds or replaces settings, <see cref="ProductOptions.Services"/> replaces services,
/// <see cref="ProductOptions.Without"/> leaves out hosted services, <see cref="ProductOptions.Sites"/> gives other sites and environments, and
/// <see cref="ProductOptions.Mirage"/> takes portals of the sample environment in place of the fakes.
/// Set the fake Dataverse up before the start, for the default site with <see cref="ProductOptions.Prepare"/>: the two applications get rights on the tables
/// that exist then, and roles are read once a minute.
/// <see cref="Services"/> has the modules, and <see cref="Logs"/> all that was logged. Disposing stops the host in good order and removes what it made,
/// and then fails when a token or a secret of its settings is in the logs or in the database.
/// </summary>
public sealed class Product : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Action<PortaqorBuilder> _register;
    private readonly ProductOptions _options;
    private readonly List<IAsyncDisposable> _owned;
    private readonly string _folder;
    private readonly IReadOnlyList<string> _secrets;
    private bool _isSearched = true;

    private Product(
        WebApplication app, Action<PortaqorBuilder> register, ProductOptions options, List<IAsyncDisposable> owned, string folder, CollectedLogs logs,
        IReadOnlyList<string> secrets)
    {
        _secrets = secrets;
        _app = app;
        _register = register;
        _options = options;
        _owned = owned;
        _folder = folder;
        Logs = logs;
    }

    /// <summary>Its connection string.</summary>
    public string Database => _options.Database!;

    public IReadOnlyList<ProductSite> Sites => _options.Sites!;

    /// <summary>The first site, which is the only one by default.</summary>
    public ProductSite Site => Sites[0];

    public FakeDataverse Dataverse => Site.Dataverse;

    public Uri Url => new(_app.Urls.Single());

    public IServiceProvider Services => _app.Services;

    public CollectedLogs Logs { get; }

    // Tests of slow readers need backpressure before the kernel takes the whole answer. macOS rejects a zero send buffer.
    internal static void SmallSendBuffer(IServiceCollection services) =>
        services.Configure<SocketTransportOptions>(options => options.CreateBoundListenSocket = endpoint =>
        {
            var socket = SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint);
            socket.SendBufferSize = OperatingSystem.IsMacOS() ? 4096 : 0;
            return socket;
        });

    /// <summary>
    /// Startup and the event reader can be ready before the listener connects. Subscribe after
    /// the cache subscribers so their initial resets finish before a test warms or counts grants.
    /// </summary>
    internal static async Task WaitForChangeListenerAsync(params Product[] instances)
    {
        foreach (var product in instances)
        {
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = product.Services.GetRequiredService<IChangeSignal>().Subscribe(Hints.Access, _ => { }, () => connected.TrySetResult());
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Builds and starts it. When it cannot start, the exception of the host is thrown.</summary>
    public static async Task<Product> StartAsync(PostgresFixture postgres, Action<PortaqorBuilder> register, ProductOptions? options = null)
    {
        var product = await BuildAsync(postgres, register, options);
        try
        {
            await product._app.StartAsync(TestContext.Current.CancellationToken);
            return product;
        }
        catch
        {
            // Another failure must not hide why it did not start.
            product._isSearched = false;
            await product.DisposeAsync();
            throw;
        }
    }

    /// <summary>Builds it without starting it, as for a command. <see cref="RunAsync"/> runs one.</summary>
    public static async Task<Product> BuildAsync(PostgresFixture postgres, Action<PortaqorBuilder> register, ProductOptions? options = null)
    {
        options ??= new ProductOptions();
        var owned = new List<IAsyncDisposable>();
        if (options.Mirage is not null) options = options with { Sites = [] };
        if (options.Sites is null)
        {
            var dataverse = await new FakeDataverse("main").StartAsync();
            var portal = await new FakePortal().StartAsync();
            owned.AddRange([dataverse, portal]);
            options = options with { Sites = [new ProductSite("customers", dataverse, dataverse.Site("customers", DataModel.Standard), portal)] };
            options.Prepare(options.Sites[0]);
        }

        options = options with { Database = options.Database ?? await Schema.CreateDatabaseAsync(postgres) };
        return await CreateAsync(register, options, owned);
    }

    /// <summary>A second instance on the same database, sites and registrations. Dispose it before the first.</summary>
    public async Task<Product> StartAnotherAsync(ProductOptions? options = null)
    {
        options ??= _options;
        var product = await CreateAsync(_register, options with { Database = options.Database ?? Database, Sites = options.Sites ?? Sites }, []);
        await product._app.StartAsync(TestContext.Current.CancellationToken);
        return product;
    }

    /// <summary>A client as a page of a site has it. Without a contact it sends no token.</summary>
    public HttpClient Client(Guid? contact = null, ProductSite? site = null)
    {
        site ??= Site;
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = Url };
        client.DefaultRequestHeaders.Add("Origin", site.Portal.Url.GetLeftPart(UriPartial.Authority));
        client.DefaultRequestHeaders.Add("Portaqor-Client", "1.0.0");
        if (contact is { } id) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", site.Portal.Token(id));
        return client;
    }

    /// <summary>Runs a command of the service, such as <c>work list</c>, and returns its exit code and everything it wrote.</summary>
    public async Task<(int Code, string Output)> RunAsync(params string[] arguments)
    {
        using var output = new StringWriter();
        var code = await Hosting.CommandLine.RunAsync(
            Services.GetServices<Hosting.IPortaqorCommand>(), arguments[0], arguments[1..], output, output, TestContext.Current.CancellationToken);
        return (code, output.ToString());
    }

    /// <summary>Stops it in good order. Disposing does it too.</summary>
    public Task StopAsync() => _app.StopAsync(CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        var stored = _isSearched ? await StoredAsync(Database) : "";
        foreach (var owned in _owned) await owned.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
        Assert.Empty(Logs.WithoutContext.Distinct());
        if (!_isSearched) return;
        Leaks.AssertNone("log", Logs.ToString(), _secrets);
        Leaks.AssertNone("database", stored, _secrets);
    }

    /// <summary>All rows of all tables as one text, without the content of files, which passes through as it is. Empty when nobody can be asked.</summary>
    internal static async Task<string> StoredAsync(string database)
    {
        const string Everything = """
            SELECT string_agg(query_to_xml(format('SELECT to_jsonb(t)::text AS row FROM %s t', c.oid::regclass), true, true, '')::text, '')
              FROM pg_class c
             WHERE c.relnamespace = 'portaqor'::regnamespace AND c.relkind IN ('r', 'p') AND NOT c.relispartition AND c.relname <> 'temporary_file_piece'
            """;
        try
        {
            await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(database) { Pooling = false, Timeout = 5 }.ConnectionString);
            await connection.OpenAsync(CancellationToken.None);
            await using var command = new NpgsqlCommand(Everything, connection) { CommandTimeout = 30 };
            return await command.ExecuteScalarAsync(CancellationToken.None) as string ?? "";
        }
        // A test that has cut the way, stopped its server or made a database without the schema. Anything else must not end in a search of nothing.
        catch (NpgsqlException exception) when (exception.IsTransient || exception is PostgresException { SqlState: "3F000" or "3D000" })
        {
            return "";
        }
    }

    /// <summary>The values of the settings that nobody may read anywhere else.</summary>
    private static List<string> SecretsOf(IReadOnlyDictionary<string, string?> settings)
    {
        var secrets = new List<string>();
        foreach (var (key, value) in settings)
        {
            var names = key.Split(':');
            if (value is null) continue;
            if (names[^1] is "Key" or "ClientSecret" or "Password" or "Secrets" || (names.Length > 1 && names[^2] == "Secrets"))
                secrets.Add(value.StartsWith("whsec_", StringComparison.Ordinal) ? value["whsec_".Length..] : value);
            else if (names is ["ConnectionStrings", _] && new NpgsqlConnectionStringBuilder(value).Password is { } password)
                secrets.Add(password);
        }

        return secrets;
    }

    private static async Task<Product> CreateAsync(Action<PortaqorBuilder> register, ProductOptions options, List<IAsyncDisposable> owned)
    {
        var folder = Directory.CreateTempSubdirectory("pq-tests-").FullName;
        var sites = options.Sites!;
        var settings = new Dictionary<string, string?> { ["ConnectionStrings:Portaqor"] = options.Database, ["Portaqor:Proxy:None"] = "true" };
        foreach (var dataverse in sites.Select(site => site.Dataverse).Distinct())
        {
            settings[$"Portaqor:Environments:{dataverse.Name}:Url"] = dataverse.Url.GetLeftPart(UriPartial.Authority);
            settings[$"Portaqor:Environments:{dataverse.Name}:Primary"] = dataverse == sites[0].Dataverse ? "true" : "false";
            var actsForContacts = sites.Any(site => site.Dataverse == dataverse && site.ActAs == "PortalUser");
            AddApplication(dataverse, "pages", actsForContacts);
            AddApplication(dataverse, "jobs", actsForContacts);
        }

        foreach (var site in sites)
        {
            var path = $"Portaqor:Sites:{site.Name}";
            var key = Path.Combine(folder, $"{site.Name}.pem");
            File.WriteAllText(key, site.Portal.Key.CertificatePem());
            settings[$"{path}:Environment"] = site.Dataverse.Name;
            settings[$"{path}:WebsiteId"] = site.Website.WebsiteId.ToString("D");
            settings[$"{path}:PermissionModel"] = site.PermissionModel;
            if (site.ActAs is not null) settings[$"{path}:ActAs"] = site.ActAs;
            settings[$"{path}:Issuer"] = site.Portal.Issuer;
            settings[$"{path}:Origin"] = site.Portal.Url.GetLeftPart(UriPartial.Authority);
            settings[$"{path}:ClientId"] = site.Portal.ClientId;
            settings[$"{path}:PublicKeys:0"] = key;
        }

        if (options.Mirage is { } mirage)
        {
            await mirage.WriteKeysAsync(folder);
            foreach (var (key, value) in mirage.Settings(folder)) settings[key] = value;
        }

        foreach (var (key, value) in options.Settings) settings[key] = value;

        var logs = new CollectedLogs();
        // Nothing of the machine that runs the tests: no environment variables and no files.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = options.EnvironmentName, ContentRootPath = folder });
        builder.Configuration.AddInMemoryCollection(settings);
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Services.AddRouting();
        builder.Logging.SetMinimumLevel(LogLevel.Information).AddProvider(logs);
        builder.AddPortaqor(p =>
        {
            p.DataverseToken(options.Mirage is { } real ? real.TokenAsync : ((request, _) => options.IsTokenServiceAway()
                ? Task.FromException<DataverseToken>(new HttpRequestException("The token service does not answer."))
                : Task.FromResult(new DataverseToken(
                    sites.First(site => site.Dataverse.Name == request.Environment).Dataverse.Token(request.Purpose is DataversePurpose.Pages ? "pages" : "jobs"),
                    DateTimeOffset.UtcNow.AddHours(1)))));
            register(p);
        });
        foreach (var service in builder.Services.Where(IsLeftOut).ToList()) builder.Services.Remove(service);
        var own = builder.Services.Count;
        options.Services(builder.Services);
        // With stand-ins for rules or rows, the tables of the registrations are invented, and the fake Dataverse does not have them.
        if (builder.Services.Skip(own).Any(service => service.ServiceType == typeof(IAccessControl) || service.ServiceType == typeof(IApplicationConnection)))
            builder.Services.Remove(builder.Services.Single(service => service.ImplementationType == typeof(NamesCheck)));
        var app = builder.Build();
        app.MapPortaqor();
        options.Map(app);
        return new Product(app, register, options, owned, folder, logs, SecretsOf(settings));

        bool IsLeftOut(ServiceDescriptor service) => service.ServiceType == typeof(IHostedService) && options.Without.Contains(service.ImplementationType);
    }

    /// <summary>An application user that may do everything here without being an administrator, which the product refuses.</summary>
    private static void AddApplication(FakeDataverse dataverse, string name, bool actsForContacts)
    {
        if (dataverse.Applications.Any(application => application.Name == name)) return;
        var role = dataverse.AddRole($"Portaqor {name}").Grant(Rights.All, [.. dataverse.Tables.Keys]).GrantServiceUser();
        if (actsForContacts) role.GrantActForContacts();
        dataverse.Application(name, role);
    }
}

/// <summary>One portal of the product.</summary>
/// <param name="Name">As in the address <c>/v1/{site}</c>.</param>
/// <param name="Dataverse">A started one. Its name is the name of the environment.</param>
/// <param name="Website">Its roles and permissions, from <see cref="FakeDataverse.Site"/>.</param>
/// <param name="Portal">A started one, which signs the tokens.</param>
/// <param name="PermissionModel">What the settings say.</param>
public sealed record ProductSite(string Name, FakeDataverse Dataverse, PowerPagesSite Website, FakePortal Portal, string PermissionModel = "Standard", string? ActAs = null);

public sealed record ProductOptions
{
    /// <summary>Added last, so they win. Null removes a value.</summary>
    public IReadOnlyDictionary<string, string?> Settings { get; init; } = new Dictionary<string, string?>();

    /// <summary>Runs after all registrations of the product: a service that is added here replaces the one of a module.</summary>
    public Action<IServiceCollection> Services { get; init; } = _ => { };

    /// <summary>What the host maps and adds beside the product.</summary>
    public Action<WebApplication> Map { get; init; } = _ => { };

    /// <summary>Types of hosted services that do not run.</summary>
    public IReadOnlyCollection<Type?> Without { get; init; } = [];

    /// <summary>Default: one site <c>customers</c> on a new Dataverse. The test disposes those that it makes itself.</summary>
    public IReadOnlyList<ProductSite>? Sites { get; init; }

    /// <summary>Tables, roles and people of the default site, before the start.</summary>
    public Action<ProductSite> Prepare { get; init; } = _ => { };

    /// <summary>Default: a new database with the newest schema.</summary>
    public string? Database { get; init; }

    /// <summary>Takes the place of <see cref="Sites"/>: portals of the sample environment, with real tokens. Then <see cref="Product.Sites"/> is empty.</summary>
    public MirageSites? Mirage { get; init; }

    public string EnvironmentName { get; init; } = Environments.Production;

    /// <summary>While it says so, the host gets no token for Dataverse.</summary>
    public Func<bool> IsTokenServiceAway { get; init; } = () => false;
}

/// <summary>Everything the host logged, one text for each entry with its scopes and exception.</summary>
public sealed class CollectedLogs : ILoggerProvider, ISupportExternalScope
{
    private readonly ConcurrentQueue<string> _entries = new();
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    public IReadOnlyCollection<string> Entries => _entries;

    /// <summary>Lines of a call that were written without environment, site or originator.</summary>
    public ConcurrentQueue<string> WithoutContext { get; } = new();

    /// <summary>For a test that measures the memory of the product: what the test keeps must not count.</summary>
    public void Clear() => _entries.Clear();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public override string ToString() => string.Join('\n', _entries);

    public void Dispose() { }

    private sealed class Logger(CollectedLogs logs, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => logs._scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = new StringBuilder($"{logLevel} {category}: {formatter(state, exception)}");
            logs._scopes.ForEachScope(
                (scope, line) => line.Append(" | ").Append(scope is IEnumerable<KeyValuePair<string, object?>> values ? string.Join(' ', values.Select(value => $"{value.Key}={value.Value}")) : scope),
                text);
            if (exception is not null) text.AppendLine().Append(exception);
            logs._entries.Enqueue(text.ToString());
            if (LogContexts.Missing(state, logs._scopes) is { } missing) logs.WithoutContext.Enqueue(missing);
        }
    }
}
