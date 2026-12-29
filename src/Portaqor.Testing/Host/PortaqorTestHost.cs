using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.Hosting;
using Portaqor.Threshold;

namespace Portaqor.Testing;

/// <summary>
/// Your registrations in the real host, in the process of the test: HTTP on a free port, PostgreSQL, a fake Dataverse and a fake portal that signs the
/// tokens. Every host has a database of its own, so tests can run at the same time.
/// </summary>
/// <remarks>
/// A change of roles, permissions or people counts at once here. In production it takes up to a minute until every instance knows it.
/// </remarks>
public sealed class PortaqorTestHost : IAsyncDisposable
{
    private const string SiteName = "customers";

    private readonly WebApplication _app;
    private readonly string _folder;
    private readonly TestDatabases _databases;
    private readonly TestLogs _logs;
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };

    private PortaqorTestHost(WebApplication app, FakeDataverse dataverse, PowerPagesSite site, FakePortal portal, TestDatabases databases, string connection, string folder, TestLogs logs)
    {
        (_app, Dataverse, Site, Portal, _databases, ConnectionString, _folder, _logs) = (app, dataverse, site, portal, databases, connection, folder, logs);
        Database = NpgsqlDataSource.Create(connection);
        dataverse.Store.Changed += ForgetAccess;
    }

    /// <summary>The Dataverse organization that the host works with.</summary>
    public FakeDataverse Dataverse { get; }

    /// <summary>Web roles and table permissions of the site <c>customers</c>.</summary>
    public PowerPagesSite Site { get; }

    /// <summary>The portal of the site. It signs the tokens, also hostile ones.</summary>
    public FakePortal Portal { get; }

    /// <summary>Address of the host.</summary>
    public Uri Url => new(_app.Urls.Single());

    /// <summary>The services of the host.</summary>
    public IServiceProvider Services => _app.Services;

    /// <summary>The database of the host. It is removed with the host.</summary>
    public string ConnectionString { get; }

    /// <summary>What the host has logged, from level Information.</summary>
    public IReadOnlyCollection<string> Logs => _logs.Lines;

    internal NpgsqlDataSource Database { get; }

    /// <summary>Starts a host. A mistake in the registrations or settings throws what your application would report.</summary>
    /// <param name="register">What your application registers. Tokens for Dataverse are registered already.</param>
    /// <param name="options">Tables, settings and services.</param>
    /// <param name="cancellationToken">Ends the start.</param>
    /// <exception cref="InvalidOperationException">There is no PostgreSQL. The message says what was tried.</exception>
    public static async Task<PortaqorTestHost> StartAsync(Action<PortaqorBuilder> register, PortaqorTestOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(register);
        options ??= new PortaqorTestOptions();
        var databases = TestDatabases.For(options.Postgres);
        var connection = await databases.CreateAsync(cancellationToken);
        var folder = Directory.CreateTempSubdirectory("portaqor-testing-").FullName;
        var (dataverse, portal) = (new FakeDataverse("main"), new FakePortal());
        PortaqorTestHost? host = null;
        try
        {
            await dataverse.StartAsync();
            await portal.StartAsync();
            var site = dataverse.Site(SiteName, options.DataModel);
            options.Prepare(dataverse, site);
            foreach (var name in new[] { "pages", "jobs" })
                dataverse.Application(name, dataverse.AddRole($"Portaqor {name}").Grant(Rights.All, [.. dataverse.Tables.Keys]).GrantServiceUser());

            var logs = new TestLogs();
            var app = Build(register, options, connection, folder, dataverse, site, portal, logs);
            host = new PortaqorTestHost(app, dataverse, site, portal, databases, connection, folder, logs);
            AddMissingRoles(app.Services, site);
            await app.StartAsync(cancellationToken);
            await host.WaitUntilReadyAsync(cancellationToken);
            return host;
        }
        catch
        {
            if (host is not null) await host.DisposeAsync();
            else await RemoveAsync(dataverse, portal, databases, connection, folder);
            throw;
        }
    }

    /// <summary>A page of the site.</summary>
    /// <param name="contactId">Who is signed in, for example from <see cref="FakeDataverse.Contact"/>. Null for a visitor.</param>
    public PageClient PageClient(Guid? contactId = null) => new(this, _http, SiteName, contactId);

    /// <summary>
    /// Fails when a text is in any table of the database, for example the name of a person that must not be stored. Upper and lower case are the
    /// same. Content that a table holds as bytes is searched as UTF-8.
    /// </summary>
    /// <exception cref="PortaqorTestException">With the tables and columns that hold it, and without the row.</exception>
    public void AssertNotStored(string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        using var connection = Database.OpenConnection();
        var tables = new List<string>();
        using (var command = new NpgsqlCommand("SELECT oid::regclass::text FROM pg_class WHERE relnamespace = 'portaqor'::regnamespace AND relkind IN ('r', 'p') AND NOT relispartition", connection))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) tables.Add(reader.GetString(0));

        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            using var command = new NpgsqlCommand($"SELECT to_jsonb(t)::text FROM {table} t", connection);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                foreach (var column in JsonElement.Parse(reader.GetString(0)).EnumerateObject())
                    if (Holds(column.Value, text)) found.Add($"{table}.{column.Name}");
            }
        }

        if (found.Count > 0) throw new PortaqorTestException($"'{text}' is stored in {string.Join(", ", found)}.");
    }

    /// <summary>Stops the host and removes its database.</summary>
    public async ValueTask DisposeAsync()
    {
        Dataverse.Store.Changed -= ForgetAccess;
        await _app.DisposeAsync();
        _http.Dispose();
        await Database.DisposeAsync();
        await RemoveAsync(Dataverse, Portal, _databases, ConnectionString, _folder);
    }

    /// <summary>
    /// The first calls and streams get 503 while Dataverse is checked and the reader of events looks for its start. A page tries again by itself, but
    /// a test would fail now and then.
    /// </summary>
    private async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        var (startup, streams, since) = (Services.GetRequiredService<StartupService>(), Services.GetRequiredService<LiveStreams>(), Stopwatch.StartNew());
        var hasApi = Services.GetRequiredService<PortaqorModel>().Settings.Workers.Api;
        while (hasApi && (!startup.TakesCalls || streams.State is null))
        {
            if (since.Elapsed > TimeSpan.FromSeconds(30)) throw new PortaqorTestException($"The host was not ready after 30 seconds. It logged:\n{string.Join('\n', Logs.TakeLast(20))}");
            await Task.Delay(TimeSpan.FromMilliseconds(5), cancellationToken);
        }
    }

    private static async Task RemoveAsync(FakeDataverse dataverse, FakePortal portal, TestDatabases databases, string connection, string folder)
    {
        await dataverse.DisposeAsync();
        await portal.DisposeAsync();
        await databases.DropAsync(connection);
        Directory.Delete(folder, recursive: true);
    }

    private static WebApplication Build(
        Action<PortaqorBuilder> register, PortaqorTestOptions options, string connection, string folder, FakeDataverse dataverse, PowerPagesSite site, FakePortal portal, TestLogs logs)
    {
        var key = Path.Combine(folder, "portal.pem");
        File.WriteAllText(key, portal.Key.CertificatePem());
        const string Prefix = $"Portaqor:Sites:{SiteName}";
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Portaqor"] = connection,
            ["Portaqor:Proxy:None"] = "true",
            [$"Portaqor:Environments:{dataverse.Name}:Url"] = dataverse.Url.GetLeftPart(UriPartial.Authority),
            [$"Portaqor:Environments:{dataverse.Name}:Primary"] = "true",
            [$"{Prefix}:Environment"] = dataverse.Name,
            [$"{Prefix}:WebsiteId"] = site.WebsiteId.ToString("D"),
            [$"{Prefix}:PermissionModel"] = options.DataModel.ToString(),
            [$"{Prefix}:Issuer"] = portal.Issuer,
            [$"{Prefix}:Origin"] = portal.Url.GetLeftPart(UriPartial.Authority),
            [$"{Prefix}:ClientId"] = portal.ClientId,
            [$"{Prefix}:PublicKeys:0"] = key,
        };
        foreach (var (name, value) in options.Settings) settings[name] = value;

        // Nothing of the machine that runs the tests: no environment variables and no files.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Production", ContentRootPath = folder });
        builder.Configuration.AddInMemoryCollection(settings);
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Services.AddRouting();
        builder.Logging.SetMinimumLevel(LogLevel.Information).AddProvider(logs);
        builder.AddPortaqor(p =>
        {
            p.DataverseToken((request, _) => Task.FromResult(
                new DataverseToken(dataverse.Token(request.Purpose is DataversePurpose.Pages ? "pages" : "jobs"), DateTimeOffset.UtcNow.AddHours(1))));
            register(p);
        });
        options.Services(builder.Services);
        var app = builder.Build();
        app.MapPortaqor();
        options.Map(app);
        return app;
    }

    /// <summary>A registration names its web roles, so a test does not have to repeat them.</summary>
    private static void AddMissingRoles(IServiceProvider services, PowerPagesSite site)
    {
        // With problems the start reports them.
        if (services.GetRequiredService<PortaqorModel>().Problems.Count > 0) return;
        var used = RuleOnRows.Everywhere(services.GetRequiredService<Registrations>()).SelectMany(entry => RuleOnRows.RulesOf(entry.Data))
            .SelectMany(entry => entry.Rule.SelfAndParts()).OfType<RolesRule>().SelectMany(rule => rule.Names);
        foreach (var name in used.Except(site.Roles().Keys, StringComparer.Ordinal).ToList()) site.Role(name);
    }

    private static bool Holds(JsonElement value, string text) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Any(member => Contains(member.Name, text) || Holds(member.Value, text)),
        JsonValueKind.Array => value.EnumerateArray().Any(item => Holds(item, text)),
        JsonValueKind.String => Contains(value.GetString()!, text) || (Bytes(value.GetString()!) is { } bytes && Contains(bytes, text)),
        _ => Contains(value.GetRawText(), text),
    };

    private static bool Contains(string stored, string text) => stored.Contains(text, StringComparison.OrdinalIgnoreCase);

    /// <summary>PostgreSQL writes a column of bytes as <c>\x</c> and hexadecimal digits.</summary>
    private static string? Bytes(string stored)
    {
        if (!stored.StartsWith(@"\x", StringComparison.Ordinal)) return null;
        var bytes = new byte[stored.Length / 2];
        return Convert.FromHexString(stored.AsSpan(2), bytes, out _, out var count) is OperationStatus.Done ? Encoding.UTF8.GetString(bytes, 0, count) : null;
    }

    private void ForgetAccess() => _app.Services.GetService<AccessFacts>()?.ClearAll();
}
