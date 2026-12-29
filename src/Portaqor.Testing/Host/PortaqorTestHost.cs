using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.Threshold;
using Portaqor.Traverse;

namespace Portaqor.Testing;

/// <summary>
/// Your registrations in the real host, in the process of the test: HTTP on a free port, PostgreSQL, a fake Dataverse and a fake portal that signs the
/// tokens. Every host has a database of its own, so tests can run at the same time.
/// </summary>
/// <remarks>
/// A change of roles, permissions or people counts at once by default. See <see cref="PortaqorTestOptions.ClearAccessOnChange"/>.
/// </remarks>
public sealed class PortaqorTestHost : IAsyncDisposable
{
    private const string SiteName = "customers";

    private readonly WebApplication _app;
    private readonly TestEnvironment _shared;
    private readonly TestLogs _logs;
    private int _isStopped;
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };

    private PortaqorTestHost(WebApplication app, TestEnvironment shared, TestLogs logs)
    {
        (_app, _shared, _logs) = (app, shared, logs);
        Database = NpgsqlDataSource.Create(shared.Connection);
        if (shared.Options.ClearAccessOnChange) Dataverse.Store.Changed += ForgetAccess;
    }

    /// <summary>The Dataverse organization that the host works with.</summary>
    public FakeDataverse Dataverse => _shared.Dataverse;

    /// <summary>Web roles and table permissions of the site <c>customers</c>.</summary>
    public PowerPagesSite Site => _shared.Site;

    /// <summary>The portal of the site. It signs the tokens, also hostile ones.</summary>
    public FakePortal Portal => _shared.Portal;

    /// <summary>Address of the host.</summary>
    public Uri Url => new(_app.Urls.Single());

    /// <summary>The services of the host.</summary>
    public IServiceProvider Services => _app.Services;

    /// <summary>The database of the host. It is removed with the host.</summary>
    public string ConnectionString => _shared.Connection;

    /// <summary>Retained host logs. By default, everything from level Information.</summary>
    public IReadOnlyCollection<string> Logs => _logs.Lines;

    internal NpgsqlDataSource Database { get; }

    internal TimeSpan EventTimeout => _shared.Options.EventTimeout;

    internal JobEngine Engine => Services.GetServices<IHostedService>().OfType<JobEngine>().Single();

    /// <summary>Starts a host. A mistake in the registrations or settings throws what your application would report.</summary>
    /// <param name="register">What your application registers. Tokens for Dataverse are registered already.</param>
    /// <param name="options">Tables, settings and services.</param>
    /// <param name="cancellationToken">Ends the start.</param>
    /// <exception cref="InvalidOperationException">There is no PostgreSQL. The message says what was tried.</exception>
    public static async Task<PortaqorTestHost> StartAsync(Action<PortaqorBuilder> register, PortaqorTestOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(register);
        options ??= new PortaqorTestOptions();
        options.Validate();
        var databases = TestDatabases.For(options.Postgres);
        var connection = await databases.CreateAsync(options.UseDatabaseTemplate, cancellationToken);
        var dataverse = new FakeDataverse("main");
        dataverse.Requests.Capture = options.DataverseRequests;
        var site = dataverse.Site(SiteName, options.DataModel, enhancedAuthorization: options.EnhancedAuthorization ? 3 : 0);
        var shared = new TestEnvironment(
            register, options, dataverse, site, new FakePortal { Capture = options.PortalRequests },
            databases, connection, Directory.CreateTempSubdirectory("portaqor-testing-").FullName);
        try
        {
            await dataverse.StartAsync();
            await shared.Portal.StartAsync();
            options.Prepare(dataverse, shared.Site);
            foreach (var name in new[] { "pages", "jobs" })
            {
                var role = dataverse.AddRole($"Portaqor {name}").Grant(Rights.All, [.. dataverse.Tables.Keys]).GrantServiceUser();
                if (options.EnhancedAuthorization) role.GrantActForContacts();
                dataverse.Application(name, role);
            }
        }
        catch
        {
            await shared.RemoveAsync();
            throw;
        }

        return await StartAsync(shared, cancellationToken);
    }

    /// <summary>
    /// Starts another instance of the same application, as in production: same registrations, database, portal and Dataverse. It ends with this host,
    /// or earlier when you dispose it.
    /// </summary>
    public Task<PortaqorTestHost> StartAnotherAsync(CancellationToken cancellationToken = default) => StartAsync(_shared, cancellationToken);

    private static async Task<PortaqorTestHost> StartAsync(TestEnvironment shared, CancellationToken cancellationToken)
    {
        PortaqorTestHost? host = null;
        try
        {
            var logs = new TestLogs(shared.Options.LogLimit);
            host = new PortaqorTestHost(Build(shared, logs), shared, logs);
            shared.Owner ??= host;
            AddMissingRoles(host.Services, shared.Site);
            await host.WaitUntilReadyAsync(cancellationToken);
            lock (shared.Instances) shared.Instances.Add(host);
            return host;
        }
        catch
        {
            if (host is not null) await host.DisposeAsync();
            else if (shared.Owner is null) await shared.RemoveAsync();
            throw;
        }
    }

    /// <summary>
    /// The instance that runs a job loses it, as when its process dies, but without the minute until the others notice. The job is queued again and has one
    /// more attempt: at once on another instance when there is one, and on the same otherwise.
    /// </summary>
    /// <param name="jobId">ID of a job. When it does not run yet, this waits for it.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <exception cref="PortaqorTestException">The job has ended.</exception>
    /// <seealso cref="LoseWorkerAfter"/>
    public async Task LoseWorkerAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        while (!await _shared.LoseAsync(jobId, cancellationToken))
        {
            await using var command = Database.CreateCommand("SELECT state FROM portaqor.job WHERE id = $1");
            command.Parameters.AddWithValue(jobId);
            if (await command.ExecuteScalarAsync(cancellationToken) is not ("queued" or "running" or "waiting")) throw new PortaqorTestException($"The job {jobId} has ended, so no worker can lose it.");
            await Task.Delay(TimeSpan.FromMilliseconds(5), cancellationToken);
        }
    }

    /// <summary>
    /// As <see cref="LoseWorkerAsync"/>, for the next job that finishes a step with this name: its result is stored, and nothing after it runs.
    /// Call it before the job starts. It happens once.
    /// </summary>
    public void LoseWorkerAfter(string step)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(step);
        _shared.LostAfter[step] = true;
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

        if (tables.Count == 0) return;
        // One round trip for every table together. Keep the results separate for the column names in the error.
        using var batch = new NpgsqlBatch(connection);
        foreach (var table in tables) batch.BatchCommands.Add(new NpgsqlBatchCommand($"SELECT to_jsonb(t) FROM {table} t"));
        using var rows = batch.ExecuteReader();
        var found = new SortedSet<string>(StringComparer.Ordinal);
        var index = 0;
        do
        {
            var table = tables[index++];
            while (rows.Read())
            {
                using var row = JsonDocument.Parse(rows.GetFieldValue<byte[]>(0));
                foreach (var column in row.RootElement.EnumerateObject())
                    if (Holds(column.Value, text)) found.Add($"{table}.{column.Name}");
            }
        }
        while (rows.NextResult());

        if (found.Count > 0) throw new PortaqorTestException($"'{text}' is stored in {string.Join(", ", found)}.");
    }

    /// <summary>Stops the host. With the first host its other instances end too, and the database is removed.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_shared.Owner != this)
        {
            await StopAsync();
            return;
        }

        PortaqorTestHost[] others;
        lock (_shared.Instances) others = [.. _shared.Instances.Where(instance => instance != this)];
        foreach (var other in others) await other.StopAsync();
        if (await StopAsync()) await _shared.RemoveAsync();
    }

    /// <returns>False when it was stopped before.</returns>
    private async Task<bool> StopAsync()
    {
        if (Interlocked.Exchange(ref _isStopped, 1) != 0) return false;
        lock (_shared.Instances) _shared.Instances.Remove(this);
        Dataverse.Store.Changed -= ForgetAccess;
        await _app.DisposeAsync();
        _http.Dispose();
        await Database.DisposeAsync();
        return true;
    }

    /// <summary>
    /// The first calls and streams get 503 while Dataverse is checked and the reader of events looks for its start. A page tries again by itself, but
    /// a test would fail now and then.
    /// </summary>
    private async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_shared.Options.StartupTimeout);
        try
        {
            await _app.StartAsync(limit.Token);
            var startup = Services.GetRequiredService<StartupService>();
            var streams = Services.GetRequiredService<LiveStreams>();
            var hasApi = Services.GetRequiredService<PortaqorModel>().Settings.Workers.Api;
            while (hasApi && (!startup.TakesCalls || streams.State is null)) await Task.Delay(TimeSpan.FromMilliseconds(5), limit.Token);
            // Only now it takes jobs.
            await Services.GetRequiredService<IInstance>().Announced.WaitAsync(limit.Token);
            if (hasApi && !_shared.Options.ClearAccessOnChange)
            {
                // The first LISTEN connection clears any decisions made before it. Let that reset
                // finish before a test starts measuring how long the cache retains a decision.
                var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var subscription = Services.GetRequiredService<IChangeSignal>().Subscribe(Hints.Access, _ => { }, () => connected.TrySetResult());
                await connected.Task.WaitAsync(limit.Token);
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PortaqorTestException($"The host was not ready after {_shared.Options.StartupTimeout.TotalSeconds} seconds. It logged:\n{string.Join('\n', Logs.TakeLast(20))}");
        }
    }

    private static WebApplication Build(TestEnvironment shared, TestLogs logs)
    {
        var (options, dataverse, portal) = (shared.Options, shared.Dataverse, shared.Portal);
        const string Prefix = $"Portaqor:Sites:{SiteName}";
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Portaqor"] = shared.Connection,
            ["Portaqor:Proxy:None"] = "true",
            [$"Portaqor:Environments:{dataverse.Name}:Url"] = dataverse.Url.GetLeftPart(UriPartial.Authority),
            [$"Portaqor:Environments:{dataverse.Name}:Primary"] = "true",
            [$"{Prefix}:Environment"] = dataverse.Name,
            [$"{Prefix}:WebsiteId"] = shared.Site.WebsiteId.ToString("D"),
            [$"{Prefix}:PermissionModel"] = options.EnhancedAuthorization ? "Enhanced" : "Standard",
            [$"{Prefix}:Issuer"] = portal.Issuer,
            [$"{Prefix}:Origin"] = portal.Url.GetLeftPart(UriPartial.Authority),
            [$"{Prefix}:ClientId"] = portal.ClientId,
            [$"{Prefix}:PublicKeys:0"] = shared.CertificatePath(),
        };
        foreach (var (name, value) in options.Settings) settings[name] = value;

        // Nothing of the machine that runs the tests: no environment variables and no files.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Production", ContentRootPath = shared.Folder });
        builder.Configuration.AddInMemoryCollection(settings);
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Services.AddRouting();
        builder.Logging.SetMinimumLevel(options.MinimumLogLevel).AddProvider(logs);
        builder.Services.AddSingleton(shared.Times());
        builder.AddPortaqor(p =>
        {
            p.DataverseToken((request, _) => Task.FromResult(
                new DataverseToken(dataverse.Token(request.Purpose is DataversePurpose.Pages ? "pages" : "jobs"), DateTimeOffset.UtcNow.AddHours(1))));
            shared.Register(p);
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

    private static bool Holds(JsonElement value, string text)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var member in value.EnumerateObject())
                    if (Contains(member.Name, text) || Holds(member.Value, text)) return true;
                return false;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                    if (Holds(item, text)) return true;
                return false;
            case JsonValueKind.String:
                var stored = value.GetString()!;
                return Contains(stored, text) || (Bytes(stored) is { } bytes && Contains(bytes, text));
            default:
                return Contains(value.GetRawText(), text);
        }
    }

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
