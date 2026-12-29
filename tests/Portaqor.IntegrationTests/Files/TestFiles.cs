using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Files;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.Tether;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Files;

/// <summary>Files on a real database, with calls made by hand instead of the pipeline.</summary>
internal sealed class TestFiles : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    public TestFiles(
        TestDatabase database,
        ITemporaryFileStore? store = null,
        IFileScanner? scanner = null,
        Action<PortaqorBuilder>? register = null,
        TimeProvider? time = null,
        IDataverseFactory? dataverse = null,
        params (string Key, string Value)[] settings)
    {
        Database = database;
        var services = new ServiceCollection();
        if (scanner is not null) services.AddSingleton(scanner);
        _services = services.BuildServiceProvider();
        var valid = Model(_services, register, settings);
        (Settings, Sites, Registrations) = (valid.Settings, valid.Sites, valid.Registrations);
        var slots = new PostgresFileStore(database);
        Temporary = new TemporaryFiles(database, database.Units, slots, store ?? slots, Settings, Log);
        Incoming = new IncomingFiles(Temporary, Settings, time ?? TimeProvider.System);
        Calls = new CallFactory(null!, null!, null!, dataverse!, null!, null!, database.Units, TimeProvider.System, NullLoggerFactory.Instance);
    }

    /// <summary>Two sites with what a test registers.</summary>
    public static PortaqorModel Model(IServiceProvider services, Action<PortaqorBuilder>? register, params (string Key, string Value)[] settings)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Portaqor"] = "Host=localhost",
            ["Portaqor:Dataverse:Url"] = "https://dataverse.example.com",
            ["Portaqor:Proxy:None"] = "true",
        };
        foreach (var name in (string[])["customers", "partners"])
        {
            var path = $"Portaqor:Sites:{name}";
            configuration[$"{path}:WebsiteId"] = Guid.NewGuid().ToString("D");
            configuration[$"{path}:PermissionModel"] = "Standard";
            configuration[$"{path}:Issuer"] = $"{name}.example.com";
            configuration[$"{path}:Origin"] = $"https://{name}.example.com";
            configuration[$"{path}:ClientId"] = "pages";
            configuration[$"{path}:PublicKeys"] = $"{name}.pem";
        }

        foreach (var (key, value) in settings) configuration[$"Portaqor:{key}"] = value;
        var builder = new PortaqorBuilder(new ServiceCollection());
        builder.DataverseToken((_, _) => Task.FromResult(new DataverseToken("token", DateTimeOffset.MaxValue)));
        register?.Invoke(builder);
        return new PortaqorModel(new ConfigurationBuilder().AddInMemoryCollection(configuration).Build(), builder, services).Require();
    }

    public TestDatabase Database { get; }

    public PortaqorSettings Settings { get; }

    public SiteRegistry Sites { get; }

    public Registrations Registrations { get; }

    public TemporaryFiles Temporary { get; }

    public IncomingFiles Incoming { get; }

    public CallFactory Calls { get; }

    public TestLog<TemporaryFiles> Log { get; } = new();

    public static FileRule Rule(int maxMb, params string[] extensions) =>
        new(maxMb * 1024L * 1024L, System.Collections.Frozen.FrozenSet.ToFrozenSet(extensions, StringComparer.Ordinal));

    public CallState Call(Guid contact, string site = "customers") => Call(new Originator(OriginatorKind.Contact, contact), site);

    public CallState Call(Originator originator, string site = "customers", JobLease? lease = null) => Calls.Create(new CallStart
    {
        Kind = lease is null ? CallKind.Operation : CallKind.Job,
        Name = "operation test",
        Site = Sites.Find(site)!,
        Originator = originator,
        Reference = "TEST-TEST",
        Services = _services,
        Run = lease is { } owned ? new TestRun(owned) : null,
    });

    /// <summary>A call of a job. Only its ID matters here.</summary>
    public CallState JobCall(Guid jobId) => Call(new Originator(OriginatorKind.Contact, Guid.NewGuid()), lease: new JobLease(jobId, 1, Guid.CreateVersion7()));

    /// <summary>Attaches a file to a new job ID, as the start of a job does.</summary>
    public async Task<Guid> AttachAsync(Guid fileId, Guid? jobId = null)
    {
        var job = jobId ?? Guid.CreateVersion7();
        var work = Database.Units.Begin();
        Incoming.Attach(work, fileId, job);
        await work.CommitAsync(TestContext.Current.CancellationToken);
        return job;
    }

    /// <summary>What the statements that end a job do with its file.</summary>
    public Task EndJobAsync(Guid jobId) => Database.ExecuteAsync("UPDATE portaqor.temporary_file SET delete_after = '-infinity' WHERE job_id = $1", jobId);

    public Task<long> CountAsync() => Database.ScalarAsync<long>("SELECT count(*) FROM portaqor.temporary_file");

    public const string UsedSlots = "SELECT count(*) FROM portaqor.temporary_file_slot WHERE file_id IS NOT NULL";

    /// <summary>Bytes in all 256 tables with content.</summary>
    public const string ContentBytes =
        """
        SELECT sum(pg_relation_size(oid) + pg_relation_size(reltoastrelid))::bigint FROM pg_class
         WHERE relnamespace = 'portaqor'::regnamespace AND relname ~ '^temporary_file_piece_\d{3}$'
        """;

    public Task<long> UsedSlotsAsync() => Database.ScalarAsync<long>(UsedSlots);

    public Task<long> ContentBytesAsync() => Database.ScalarAsync<long>(ContentBytes);

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    private sealed class TestRun(JobLease lease) : IJobRun
    {
        public JobStop Stop => JobStop.None;

        public DateTimeOffset CreatedAt => DateTimeOffset.UnixEpoch;

        public JobLease Lease => lease;

        public Task<TValue> StepAsync<TValue>(string name, Func<StepContext, CancellationToken, Task<TValue>> run, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<TValue> StartOnceAsync<TValue>(
            string name, Func<StepContext, CancellationToken, Task<TValue>> start, Func<StepContext, CancellationToken, Task<(bool IsFound, TValue Value)>> confirm,
            Backoff every, TimeSpan confirmFor, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<TValue> PollAsync<TValue>(
            string name, Func<CancellationToken, Task<(bool IsFound, TValue Value)>> probe, Backoff every, TimeSpan deadline, TValue none, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task DisallowCancelAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ReleaseFileAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Guid StepId(string name) => throw new NotSupportedException();

        public void BeginPart(string key) => throw new NotSupportedException();

        public Task ReportAsync(JobProgress progress, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<JobInput<TValue>> WaitForAsync<TValue>(string input, TimeSpan deadline, string? key, CancellationToken cancellationToken) where TValue : class => throw new NotSupportedException();

        public Task<JobInput<TValue>?> TryWaitForAsync<TValue>(string input, TimeSpan deadline, string? key, CancellationToken cancellationToken) where TValue : class => throw new NotSupportedException();

        public Task DelayAsync(TimeSpan delay, string? key, CancellationToken cancellationToken) => throw new NotSupportedException();

        public void PartlySucceeded(IReadOnlyCollection<ItemFailure> failures) => throw new NotSupportedException();
    }
}

/// <summary>Keeps what was logged.</summary>
internal sealed class TestLog<T> : ILogger<T>
{
    public System.Collections.Concurrent.ConcurrentQueue<string> Texts { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Texts.Enqueue(formatter(state, exception));
}
