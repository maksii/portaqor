using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Files;
using Portaqor.Hosting;
using Portaqor.IntegrationTests.Files;
using Portaqor.IntegrationTests.Logs;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>Registers the system originator of a job that a test queues directly.</summary>
internal static class JobCaller
{
    public static void Register(PortaqorBuilder p, string name, params string[] sites) =>
        p.Caller(name, CallerSignIn.ApiKey("X-Key")).OnSites(sites).Event<Note>("requested").EventId(input => input.Text)
            .Handle((_, _, _) => Task.CompletedTask);

    public static Dictionary<string, string?> Settings(string name) =>
        new() { [$"Portaqor:Callers:{name}:KeyHashes"] = $"sha256:{new string('a', 64)}" };
}

/// <summary>
/// One database with any number of instances of the job engine in this process. The engine, the schedules and the audit are the real ones.
/// Permissions, files and the doorbell are small fakes that a test can script.
/// </summary>
internal sealed class JobLab : IAsyncDisposable
{
    private readonly List<JobInstance> _instances = [];
    private readonly Action<PortaqorBuilder> _register;

    private JobLab(string connectionString, Action<PortaqorBuilder> register)
    {
        ConnectionString = connectionString;
        Source = NpgsqlDataSource.Create(connectionString);
        _register = register;
    }

    /// <summary>Times that a test can wait for. The relations between them are those of the product.</summary>
    public static EngineTimes Short { get; } = new()
    {
        Lease = TimeSpan.FromSeconds(3),
        RenewEvery = TimeSpan.FromSeconds(0.5),
        StopAfter = TimeSpan.FromSeconds(2),
        PollEvery = TimeSpan.FromSeconds(0.2),
        SweepEvery = TimeSpan.FromSeconds(0.2),
        SweepAfterConnected = TimeSpan.FromSeconds(1),
        AskLostAgain = TimeSpan.FromSeconds(0.5),
        CheckAccessEvery = TimeSpan.FromSeconds(0.5),
        AccessTimeLimit = TimeSpan.FromSeconds(1),
        HoldAccess = TimeSpan.FromSeconds(1.5),
        LongPause = TimeSpan.FromSeconds(0.5),
        PollInPlace = TimeSpan.FromSeconds(1),
        ReportEvery = TimeSpan.FromSeconds(0.5),
        Grace = TimeSpan.FromSeconds(0.5),
        ShutdownLimit = TimeSpan.FromSeconds(2),
        QueryLimit = TimeSpan.FromSeconds(3),
        RegisterSchedulesEvery = TimeSpan.FromSeconds(1),
    };

    public static CancellationToken Token => TestContext.Current.CancellationToken;

    public string ConnectionString { get; }

    /// <summary>For the test itself. The instances have pools of their own.</summary>
    public NpgsqlDataSource Source { get; }

    public FakeAccess Access { get; } = new();

    public FakeFiles Files { get; } = new();

    public SignalHub Signals { get; } = new();

    public ConcurrentQueue<(string Work, string? Outcome, Exception? Error)> Journal { get; } = new();

    public ConcurrentQueue<string> Logs { get; } = new();

    public ConcurrentQueue<string> WithoutContext { get; } = new();

    public static async Task<JobLab> CreateAsync(PostgresFixture postgres, Action<PortaqorBuilder> register) =>
        new(await postgres.CreateDatabaseAsync("jobs", MigrateAsync), register);

    public static async Task<JobLab> CreateAsync(PostgresServer server, Action<PortaqorBuilder> register) =>
        new(await server.CreateDatabaseAsync("jobs", MigrateAsync), register);

    /// <summary>Builds an instance. Its loops run after <see cref="JobInstance.StartAsync"/>.</summary>
    public JobInstance Add(JobInstanceOptions? options = null)
    {
        options ??= new JobInstanceOptions();
        var instance = new JobInstance(this, options.Register ?? _register, options);
        _instances.Add(instance);
        return instance;
    }

    public async Task<JobInstance> StartAsync(JobInstanceOptions? options = null)
    {
        var instance = Add(options);
        await instance.StartAsync();
        return instance;
    }

    public int LivingSlots => _instances.Where(instance => !instance.IsStopped).Sum(instance => instance.Settings.Workers.Count);

    public async Task<T?> ScalarAsync<T>(string sql, params object[] values)
    {
        await using var command = Command(sql, values);
        return await command.ExecuteScalarAsync(Token) is T value ? value : default;
    }

    public async Task<int> ExecuteAsync(string sql, params object[] values)
    {
        await using var command = Command(sql, values);
        return await command.ExecuteNonQueryAsync(Token);
    }

    public async Task<List<string>> ListAsync(string sql, params object[] values)
    {
        await using var command = Command(sql, values);
        await using var reader = await command.ExecuteReaderAsync(Token);
        var rows = new List<string>();
        while (await reader.ReadAsync(Token)) rows.Add(string.Join(' ', Enumerable.Range(0, reader.FieldCount).Select(index => reader.IsDBNull(index) ? "-" : reader.GetValue(index).ToString())));
        return rows;
    }

    public Task<string?> StateAsync(Guid job) => ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", job);

    public Task WaitForAsync(Guid job, string state, TimeSpan? within = null) =>
        Eventually.PassesAsync(async () => Assert.Equal(state, await StateAsync(job)), within);

    /// <summary>The kinds of all entries of the timeline in their order.</summary>
    public Task<List<string>> TimelineAsync(Guid job) => ListAsync("SELECT kind FROM portaqor.job_timeline WHERE job_id = $1 ORDER BY seq", job);

    public async ValueTask DisposeAsync()
    {
        foreach (var instance in _instances) await instance.DisposeAsync();
        await Source.DisposeAsync();
        Assert.Empty(WithoutContext.Distinct());
        Leaks.AssertNone("log", string.Join('\n', Logs), []);
    }

    private NpgsqlCommand Command(string sql, object[] values)
    {
        var command = Source.CreateCommand(sql);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return command;
    }

    private static async Task MigrateAsync(string template)
    {
        await Schema.MigrateAsync(template);
        await using var source = NpgsqlDataSource.Create(template);
        // A table of the consumer. Two owners at once would leave two rows that overlap. Numbers instead of times, because the clock of a server can be set back.
        await using var add = source.CreateCommand("""
            CREATE SEQUENCE work_order;
            CREATE TABLE work_done (id bigint GENERATED ALWAYS AS IDENTITY, job uuid, attempt int, step text, worker text,
                began bigint NOT NULL DEFAULT nextval('work_order'), ended bigint, ended_at timestamptz);
            """);
        await add.ExecuteNonQueryAsync();
    }
}

internal sealed record JobInstanceOptions
{
    public EngineTimes Times { get; init; } = JobLab.Short;

    public int Workers { get; init; } = 4;

    /// <summary>Other registrations than the lab, for an upgrade.</summary>
    public Action<PortaqorBuilder>? Register { get; init; }

    /// <summary>Added last.</summary>
    public IReadOnlyDictionary<string, string?> Settings { get; init; } = new Dictionary<string, string?>();

    /// <summary>Port of a <see cref="Storage.CutConnection"/> in front of PostgreSQL.</summary>
    public int? Port { get; init; }

    /// <summary>Schemas that PostgreSQL searches first, for a clock that a test sets.</summary>
    public string? SearchPath { get; init; }

    public TimeProvider Time { get; init; } = TimeProvider.System;

    public Action<IServiceCollection> Services { get; init; } = _ => { };

    /// <summary>Environments whose checks have not succeeded.</summary>
    public IReadOnlyList<string> Unchecked { get; init; } = [];
}

/// <summary>One instance of the service, without its HTTP part.</summary>
internal sealed class JobInstance : IAsyncDisposable
{
    private readonly JobInstanceOptions _options;
    private readonly FakeLifetime _lifetime = new();
    private readonly List<IHostedService> _hosted;

    public JobInstance(JobLab lab, Action<PortaqorBuilder> register, JobInstanceOptions options)
    {
        _options = options;
        Lab = lab;
        var builder = new NpgsqlConnectionStringBuilder(lab.ConnectionString);
        if (options.Port is { } port) (builder.Port, builder.Timeout) = (port, 2);
        if (options.SearchPath is { } path) builder.SearchPath = path;
        var connection = builder.ConnectionString;
        Database = new LabDatabase(connection);
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Portaqor"] = connection,
            ["Portaqor:Environments:main:Url"] = "https://main.example.com",
            ["Portaqor:Environments:main:Primary"] = "true",
            ["Portaqor:Environments:other:Url"] = "https://other.example.com",
            ["Portaqor:Proxy:None"] = "true",
            ["Portaqor:Workers:Count"] = options.Workers.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        foreach (var (name, environment) in new[] { ("customers", "main"), ("partners", "main"), ("staff", "main"), ("shop", "other") })
        {
            var site = $"Portaqor:Sites:{name}";
            settings[$"{site}:Environment"] = environment;
            settings[$"{site}:WebsiteId"] = Guid.NewGuid().ToString("D");
            settings[$"{site}:PermissionModel"] = "Standard";
            settings[$"{site}:Issuer"] = $"{name}.example.com";
            settings[$"{site}:Origin"] = $"https://{name}.example.com";
            settings[$"{site}:ClientId"] = "pages";
            settings[$"{site}:PublicKeys:0"] = $"{name}.pem";
        }

        foreach (var (key, value) in options.Settings) settings[key] = value;
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Information).AddProvider(new LabLogger(lab.Logs, lab.WithoutContext)));
        services.AddSingleton(Host.CreateEmptyApplicationBuilder(null).Environment);
        services.AddSingleton<IHostApplicationLifetime>(_lifetime);
        services.AddSingleton(options.Time);
        services.AddSingleton(options.Times);
        var portaqor = new PortaqorBuilder(services);
        portaqor.DataverseToken((_, _) => Task.FromResult(new DataverseToken("token", DateTimeOffset.MaxValue)));
        register(portaqor);
        HostingSetup.Add(services, portaqor);
        // Only the work of Traverse runs in the background.
        foreach (var other in services.Where(service => service.ServiceType == typeof(IHostedService)
            && service.ImplementationType != typeof(JobEngine) && service.ImplementationType != typeof(ScheduleRunner)).ToList()) services.Remove(other);
        services.AddSingleton<IDatabase>(Database);
        services.AddSingleton<IChangeSignal>(lab.Signals);
        services.AddSingleton<IInstance>(new LabInstance(lab, Id));
        services.AddSingleton<IAccessControl>(lab.Access);
        services.AddSingleton<IIncomingFiles>(lab.Files);
        services.AddSingleton<IRequestJournal>(new LabJournal(lab.Journal));
        services.AddSingleton<IRedactor>(new TestRedactor());
        services.AddSingleton<ILogSwitches>(new NoLogSwitches());
        options.Services(services);
        Services = services.BuildServiceProvider();
        _hosted = [.. Services.GetServices<IHostedService>()];
    }

    public JobLab Lab { get; }

    public Guid Id { get; } = Guid.CreateVersion7();

    public LabDatabase Database { get; }

    public ServiceProvider Services { get; }

    public bool IsStopped { get; private set; }

    public PortaqorSettings Settings => Services.GetRequiredService<PortaqorSettings>();

    public SiteRegistry Sites => Services.GetRequiredService<SiteRegistry>();

    public Registrations Registrations => Services.GetRequiredService<Registrations>();

    public WorkUnits Units => Services.GetRequiredService<WorkUnits>();

    public async Task StartAsync()
    {
        Services.GetRequiredService<StartupState>().Complete(Sites.Environments.Where(environment => _options.Unchecked.Contains(environment.Name)));
        foreach (var service in _hosted) await service.StartAsync(CancellationToken.None);
    }

    /// <summary>As the host does it: first the signal, then the services.</summary>
    public async Task StopAsync()
    {
        if (IsStopped) return;
        IsStopped = true;
        _lifetime.Stop();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var service in _hosted.AsEnumerable().Reverse()) await service.StopAsync(limit.Token);
    }

    /// <summary>A page call of a contact or, with a key, of a visitor.</summary>
    public CallState Call(Guid? contact = null, string site = "customers", byte[]? key = null, CallDefinition? definition = null, Originator? originator = null) =>
        Services.GetRequiredService<CallFactory>().Create(new CallStart
        {
            Kind = CallKind.Operation,
            Name = "operation test",
            Site = Sites.Find(site)!,
            Originator = originator ?? (contact is { } id ? new Originator(OriginatorKind.Contact, id) : new Originator(OriginatorKind.Visitor)),
            VisitorKeyHash = key,
            Reference = Calls.Reference.New(),
            Services = Services,
            Definition = definition,
        });

    /// <summary>Stores a job as the route of the pipeline does it, without asking the rule.</summary>
    public async Task<Guid> StartJobAsync(string type, object input, CallState call, Func<JobStart, JobStart>? change = null)
    {
        var start = JobStart.For(call, Registrations.Jobs[type], input);
        start = change?.Invoke(start) ?? start;
        var work = Units.Begin();
        Services.GetRequiredService<IJobStarter>().Add(work, start);
        await work.CommitAsync(JobLab.Token);
        return start.Id;
    }

    public Task<Guid> StartJobAsync(string type, object input, Guid contact, string site = "customers") => StartJobAsync(type, input, Call(contact, site));

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await Services.DisposeAsync();
        await Database.DisposeAsync();
        _lifetime.Dispose();
    }
}

internal sealed class LabDatabase(string connectionString) : IDatabase, IAsyncDisposable
{
    public NpgsqlDataSource Source { get; } = NpgsqlDataSource.Create(connectionString + ";Max Auto Prepare=100;Write Buffer Size=32768;No Reset On Close=true");

    public NpgsqlDataSource Unprepared => Source;

    public bool IsAvailable => true;

    public async ValueTask<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await Source.OpenConnectionAsync(cancellationToken);
        }
        catch (Exception exception) when (DatabaseErrors.IsLostConnection(exception))
        {
            throw new PortaqorException(ErrorCode.Unavailable, "PostgreSQL cannot be reached.", exception);
        }
    }

    public ValueTask DisposeAsync() => Source.DisposeAsync();
}

internal sealed class LabInstance(JobLab lab, Guid id) : IInstance
{
    public Guid Id => id;

    public int LivingSlots => lab.LivingSlots;

    public IReadOnlyList<string> SilentScopes => [];

    public Task Announced => Task.CompletedTask;
}

/// <summary>The doorbell between the instances of one lab.</summary>
internal sealed class SignalHub : IChangeSignal
{
    private readonly ConcurrentDictionary<Guid, (string Prefix, Action<string> Receive)> _receivers = new();

    /// <summary>True: every hint is lost.</summary>
    public bool IsBroken { get; set; }

    /// <summary>Deliver before Ring returns, when a test needs an exact order between a hint and a database answer.</summary>
    public bool DeliverInline { get; set; }

    public ConcurrentQueue<string> Hints { get; } = new();

    public void Ring(string hint)
    {
        Hints.Enqueue(hint);
        if (IsBroken) return;
        foreach (var (prefix, receive) in _receivers.Values)
        {
            if (!hint.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (DeliverInline) receive(hint[prefix.Length..]);
            else ThreadPool.QueueUserWorkItem(_ => receive(hint[prefix.Length..]));
        }
    }

    public IDisposable Subscribe(string prefix, Action<string> receive, Action? connected = null)
    {
        var id = Guid.NewGuid();
        _receivers[id] = (prefix, receive);
        connected?.Invoke();
        return new Subscription(() => _receivers.TryRemove(id, out _));
    }

    private sealed class Subscription(Action end) : IDisposable
    {
        public void Dispose() => end();
    }
}

/// <summary>Evaluates rules with scripted facts, so that a test can take access away while a job runs.</summary>
internal sealed class FakeAccess : IAccessControl
{
    public Task<bool> MayCreateAsync(CallState call, string table, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken) => throw new NotSupportedException();

    private readonly ConcurrentDictionary<(Guid Contact, string Site), string[]> _roles = new();

    /// <summary>Contacts that are not active any more.</summary>
    public ConcurrentDictionary<Guid, bool> Inactive { get; } = new();

    /// <summary>Rows that nobody may use.</summary>
    public ConcurrentDictionary<Guid, bool> RefusedRows { get; } = new();

    /// <summary>The answer of every custom rule.</summary>
    public Func<AccessRequest, bool> Custom { get; set; } = _ => true;

    /// <summary>The row that a custom rule finds.</summary>
    public Guid? Found { get; set; }

    /// <summary>True: Dataverse does not answer.</summary>
    public bool IsDown { get; set; }

    /// <summary>True: a list has no permission at all.</summary>
    public bool HasNoRows { get; set; }

    public ConcurrentQueue<(string Label, string Rule, TimeSpan MaxAge, CallKind Kind, long At)> Asked { get; } = new();

    public void Roles(Guid contact, string site, params string[] roles) => _roles[(contact, site)] = roles;

    public Task<Decision> DecideAsync(AccessRequest request, CancellationToken cancellationToken)
    {
        Asked.Enqueue((request.Rules.Label, request.Rules.Rule.ToString()!, request.MaxAge, request.Call.Kind, TimeProvider.System.GetTimestamp()));
        if (IsDown) throw new PortaqorException(ErrorCode.Unavailable, "Dataverse does not answer.");
        var contact = request.Call.Originator.ContactId;
        var roles = contact is { } id ? _roles.GetValueOrDefault((id, request.Call.Site.Name), []) : [];
        var authorization = new AuthorizationInfo(request.Rules.Rule.ToString()!, roles);
        if (!Allows(request.Rules.Rule)) return Task.FromResult(Decision.Denied(authorization, "The fake says no."));
        var everything = new RowAccess.Application(RowPredicate.Everything);
        var row = request.Rules.Target switch
        {
            TargetKind.Record => request.RecordId,
            TargetKind.FoundRecord => Found,
            _ => null,
        };
        return Task.FromResult(request.Rules.Target switch
        {
            TargetKind.None => Decision.Allowed(authorization),
            TargetKind.List or TargetKind.Create => Decision.Allowed(authorization, HasNoRows ? new RowAccess.Refused("nothing") : everything),
            _ when row is not { } known || RefusedRows.ContainsKey(known) => Decision.Denied(authorization, "No such row.", noRow: true),
            _ => Decision.Allowed(authorization, everything, new CheckedRow(request.Rules.Table!, row!.Value, "W/\"1\"", new Row(request.Rules.Table!, row.Value, new Dictionary<string, object?>()), 0, everything)),
        });

        bool Allows(Rule rule) => rule switch
        {
            SignedInRule => IsActive(),
            BaselineRule => IsActive(),
            RolesRule named => IsActive() && named.Names.Intersect(roles).Any(),
            SystemsRule => request.Call.Originator.Kind is OriginatorKind.System or OriginatorKind.Schedule,
            OwnerRule => request.IsOwner,
            CustomRule => Custom(request),
            AllRule all => all.Parts.All(Allows),
            AnyRule any => any.Parts.Any(Allows),
            _ => false,
        };

        bool IsActive() => contact is { } known && !Inactive.ContainsKey(known);
    }

    public Task<CheckedUpdate> CheckUpdateAsync(CallState call, DataRules rules, CheckedRow row, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<IReadOnlyList<CreateAnswer>> CheckCreatesAsync(CallState call, DataRules rules, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<CheckedRow> CheckDeleteAsync(CallState call, DataRules rules, CheckedRow row, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<CheckedLink> CheckLinkAsync(CallState call, DataRules rules, CheckedRow row, string relationship, Guid otherId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<IReadOnlyList<ScopeAnswer>> DecideScopesAsync(CallState call, IReadOnlyList<(ScopeDefinition Scope, ScopeKey Key)> scopes, TimeSpan maxAge, string?[]? reasons, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ScopeAnswer>>([.. scopes.Select(_ => ScopeAnswer.Allowed)]);

    public void AccessChanged(EnvironmentRuntime environment, string table, Guid? id, IReadOnlyCollection<string>? names) { }

    public Task<IReadOnlyList<string>> ExplainAsync(AccessRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task CheckStampAsync(CallState call, DataRules rules, string table, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<IReadOnlyList<string>> ExplainOperationAsync(AccessRequest request, AccessRequest? notes, string notAsked, string? updates, CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>Keeps files in memory and remembers what happened to them.</summary>
internal sealed class FakeFiles : IIncomingFiles
{
    public ConcurrentDictionary<Guid, string> Stored { get; } = new();

    public ConcurrentQueue<(Guid File, Guid Job)> Attached { get; } = new();

    public ConcurrentQueue<Guid> Released { get; } = new();

    public Task<IReceivedFile> ReceiveAsync(CallState call, FileRule rule, string? name, string? contentType, Stream content, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<StoredFile> StoreAsync(CallState call, FileRule rule, string? name, string? contentType, Stream content, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<StoredFile> CopyAsync(CallState call, FileRule rule, IncomingFile file, CancellationToken cancellationToken)
    {
        var id = Guid.CreateVersion7();
        Stored[id] = file.Name;
        return Task.FromResult(new StoredFile(id, file.Name, [1], 1));
    }

    public void Attach(UnitOfWork work, Guid fileId, Guid jobId) => work.OnCommitted(() => Attached.Enqueue((fileId, jobId)));

    public Task<IncomingFile> OpenAsync(CallState call, Guid fileId, CancellationToken cancellationToken) => Stored.TryGetValue(fileId, out var name)
        ? Task.FromResult<IncomingFile>(new FakeFile(name))
        : throw new PermanentJobException("Upload the file again.");

    public Task DeleteAsync(Guid fileId, CancellationToken cancellationToken)
    {
        Stored.TryRemove(fileId, out _);
        return Task.CompletedTask;
    }

    public Task ReleaseAsync(Guid fileId)
    {
        Released.Enqueue(fileId);
        return Task.CompletedTask;
    }
}

internal sealed class FakeFile(string name) : IncomingFile
{
    public override string Name => name;

    public override string ContentType => "text/csv";

    public override Task<Stream> OpenReadAsync(CancellationToken cancellationToken) => Task.FromResult<Stream>(new MemoryStream([1, 2, 3]));
}

internal sealed class LabJournal(ConcurrentQueue<(string Work, string? Outcome, Exception? Error)> entries) : IRequestJournal
{
    public void Completed(CallState call, int? status, string? code, Exception? error) => entries.Enqueue((call.Name, code, error));

    public void Refused(SiteRuntime? site, string reference, RefusalReason reason, string? detail, System.Net.IPAddress? address, string? caller = null) => throw new NotSupportedException();

    public void StreamLost(CallState call, ErrorCode code, RowReference? record, string reason) => throw new NotSupportedException();
}

internal sealed class NoLogSwitches : ILogSwitches
{
    public bool IsDetailed(CallState call) => false;

    public void Add(UnitOfWork work, LogSwitch entry) => throw new NotSupportedException();

    public void End(UnitOfWork work, Guid id) => throw new NotSupportedException();
}

internal sealed class FakeLifetime : IHostApplicationLifetime, IDisposable
{
    private readonly CancellationTokenSource _stopping = new();

    public CancellationToken ApplicationStarted => CancellationToken.None;

    public CancellationToken ApplicationStopping => _stopping.Token;

    public CancellationToken ApplicationStopped => CancellationToken.None;

    public void Stop() => _stopping.Cancel();

    public void StopApplication() => Stop();

    public void Dispose() => _stopping.Dispose();
}

/// <summary>Every line with its level and all values of its scopes.</summary>
internal sealed class LabLogger(ConcurrentQueue<string> lines, ConcurrentQueue<string> withoutContext) : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose() { }

    private sealed class Logger(LabLogger owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var scopes = new List<string>();
            owner._scopes.ForEachScope((scope, list) =>
            {
                if (scope is IEnumerable<KeyValuePair<string, object?>> values) list.AddRange(values.Select(value => $"{value.Key}={value.Value}"));
            }, scopes);
            owner.Write($"{logLevel} {category}: {formatter(state, exception)} [{string.Join(' ', scopes)}] {exception}");
            if (LogContexts.Missing(state, owner._scopes) is { } missing) owner.Note(missing);
        }
    }

    private void Write(string line) => lines.Enqueue(line);

    private void Note(string missing) => withoutContext.Enqueue(missing);
}

/// <summary>Inputs and results of the test jobs.</summary>
internal sealed record Note(string Text);

internal sealed record RowInput(Guid Id);

internal sealed record Answer(string Text, int Number = 0);

internal static class JsonText
{
    public static string Of(object value) => JsonSerializer.Serialize(value, PortaqorJson.Plain);
}
