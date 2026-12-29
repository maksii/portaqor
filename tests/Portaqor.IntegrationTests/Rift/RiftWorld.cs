using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>The product with callers, a database and a fake Dataverse. Modules that are not built yet have small stand-ins here.</summary>
internal sealed class RiftWorld : IAsyncDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
    private readonly List<Product> _instances = [];

    public ListedRefusals Journal { get; private init; } = new();

    public Product Product => _instances[0];

    public FakeDataverse Dataverse => Product.Dataverse;

    public static CancellationToken Token => TestContext.Current.CancellationToken;

    public static async Task<RiftWorld> StartAsync(
        PostgresFixture postgres, Action<PortaqorBuilder> register, Dictionary<string, string?>? settings = null, TimeProvider? time = null, Action<IServiceCollection>? services = null,
        IReadOnlyList<ProductSite>? sites = null, string? database = null, bool runsJobs = false, TrackedTable? table = null)
    {
        var journal = new ListedRefusals();
        return await StartAsync(postgres, register, new ProductOptions
        {
            Settings = settings ?? [],
            Without = runsJobs ? [] : [typeof(JobEngine)],
            Sites = sites,
            Database = database,
            Services = all =>
            {
                all.AddSingleton<IRequestJournal>(journal);
                if (table is not null) Connect(all, real => new ScriptedConnection(real) { Table = table });
                if (time is not null) all.AddSingleton(time);
                services?.Invoke(all);
            },
        }, journal);
    }

    public static async Task<RiftWorld> StartAsync(PostgresFixture postgres, Action<PortaqorBuilder> register, ProductOptions options, ListedRefusals? journal = null)
    {
        var world = new RiftWorld { Journal = journal ?? new() };
        world._instances.Add(await Product.StartAsync(postgres, register, options with
        {
            Services = all =>
            {
                // The engine looks for work often, so that tests are quick.
                all.AddSingleton(new EngineTimes { PollEvery = TimeSpan.FromSeconds(0.1), CheckAccessEvery = TimeSpan.FromSeconds(1) });
                options.Services(all);
            },
        }));
        return world;
    }

    public async Task<Product> AddInstanceAsync()
    {
        var instance = await Product.StartAnotherAsync();
        _instances.Add(instance);
        return instance;
    }

    public Task WaitForJobsAsync(string state, int count) =>
        Eventually.PassesAsync(async () => Assert.Equal(count, await ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = $1", state)), TimeSpan.FromSeconds(20));

    /// <summary>Sends an event and returns status, answer and headers.</summary>
    public Task<Answer> SendAsync(string caller, string @event, string body, params (string Name, string Value)[] headers) =>
        SendAsync($"/v1/hooks/{caller}/{@event}", new ByteArrayContent(Encoding.UTF8.GetBytes(body)), headers);

    public async Task<Answer> SendAsync(string address, HttpContent content, (string Name, string Value)[] headers, Product? on = null)
    {
        content.Headers.ContentType ??= new("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri((on ?? Product).Url, address)) { Content = content };
        foreach (var (name, value) in headers) (request.Headers.TryAddWithoutValidation(name, value) ? null : request.Content.Headers)?.TryAddWithoutValidation(name, value);
        using var response = await _http.SendAsync(request, Token);
        var text = await response.Content.ReadAsStringAsync(Token);
        return new Answer(response.StatusCode, text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text), response.Headers.RetryAfter?.Delta);
    }

    /// <summary>
    /// Sends a request with exactly these header lines and returns the status. <see cref="HttpClient"/> would join two headers with one name.
    /// </summary>
    public async Task<HttpStatusCode> SendLinesAsync(string address, string body, params (string Name, string Value)[] headers)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(Product.Url.Host, Product.Url.Port, Token);
        var stream = client.GetStream();
        var lines = string.Concat(headers.Select(header => $"{header.Name}: {header.Value}\r\n"));
        await stream.WriteAsync(Encoding.UTF8.GetBytes($"POST {address} HTTP/1.1\r\nHost: x\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n{lines}\r\n{body}"), Token);
        var buffer = new byte[4096];
        var count = await stream.ReadAsync(buffer, Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Token);
        return (HttpStatusCode)int.Parse(Encoding.ASCII.GetString(buffer, 0, count).Split(' ')[1], CultureInfo.InvariantCulture);
    }

    public async Task<T> ScalarAsync<T>(string sql, params object[] parameters)
    {
        await using var command = Command(sql, parameters);
        return (T)(await command.ExecuteScalarAsync(Token))!;
    }

    public async Task ExecuteAsync(string sql, params object[] parameters)
    {
        await using var command = Command(sql, parameters);
        await command.ExecuteNonQueryAsync(Token);
    }

    /// <summary>Events and jobs. A row without an event name only remembers a signed message.</summary>
    public async Task<(long Events, long Jobs)> CountAsync() =>
        (await ScalarAsync<long>("SELECT count(*) FROM portaqor.incoming_event WHERE event <> ''"), await ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));

    /// <summary>Everything in the database as text, to search for something that must not be there.</summary>
    public async Task<string> DumpAsync()
    {
        var tables = new List<string>();
        await using (var command = Command("SELECT table_name FROM information_schema.tables WHERE table_schema = 'portaqor' AND table_type = 'BASE TABLE'", []))
        await using (var reader = await command.ExecuteReaderAsync(Token))
        {
            while (await reader.ReadAsync(Token)) tables.Add(reader.GetString(0));
        }

        var text = new StringBuilder();
        foreach (var table in tables) text.AppendLine(await ScalarAsync<string>($"SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM portaqor.\"{table}\" t"));
        return text.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        for (var index = _instances.Count - 1; index >= 0; index--) await _instances[index].DisposeAsync();
    }

    private NpgsqlCommand Command(string sql, object[] parameters)
    {
        var command = Product.Services.GetRequiredService<IDatabase>().Source.CreateCommand(sql);
        foreach (var parameter in parameters) command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        return command;
    }

    /// <summary>Puts something between the product and its real connection.</summary>
    public static void Connect(IServiceCollection services, Func<IApplicationConnection, IApplicationConnection> wrap) =>
        services.AddSingleton(provider => wrap(ActivatorUtilities.CreateInstance<ApplicationConnection>(provider)));
}

/// <summary>The real connection, except for what a test decides itself.</summary>
internal sealed class ScriptedConnection(IApplicationConnection real) : IApplicationConnection
{
    /// <summary>Gives positions and failures at exact points, which the fake Dataverse cannot.</summary>
    public TrackedTable? Table { get; init; }

    /// <summary>Whether Dataverse is away when somebody asks who Portaqor is there.</summary>
    public Func<bool> HasNoIdentity { get; init; } = () => false;

    public Task<ChangePage> ReadChangesAsync(EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, string? marker, CancellationToken cancellationToken) =>
        Table is null ? real.ReadChangesAsync(environment, table, columns, marker, cancellationToken) : Task.FromResult(Table.Read(marker));

    public Task<ApplicationIdentity> WhoAmIAsync(EnvironmentRuntime environment, CancellationToken cancellationToken) =>
        HasNoIdentity() ? throw new PortaqorException(ErrorCode.Unavailable, "Dataverse is away.") : real.WhoAmIAsync(environment, cancellationToken);

    public Task<Guid> ReadOrganizationAsync(EnvironmentRuntime environment, CancellationToken cancellationToken) =>
        real.ReadOrganizationAsync(environment, cancellationToken);

    public Task<IReadOnlyList<Row>> QueryAsync(EnvironmentRuntime environment, FetchQuery query, DataversePurpose purpose, CancellationToken cancellationToken) =>
        real.QueryAsync(environment, query, purpose, cancellationToken);

    public Task<IReadOnlyList<IReadOnlyList<Row>>> QueryManyAsync(EnvironmentRuntime environment, IReadOnlyList<FetchQuery> queries, DataversePurpose purpose, CancellationToken cancellationToken) =>
        real.QueryManyAsync(environment, queries, purpose, cancellationToken);

    public Task<IReadOnlyList<Row>?> FindRowsAsync(
        EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken) =>
        real.FindRowsAsync(environment, table, columns, where, most, purpose, cancellationToken);

    public Task<IReadOnlyList<Guid>?> FindIdsAsync(EnvironmentRuntime environment, string table, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken) =>
        real.FindIdsAsync(environment, table, where, most, purpose, cancellationToken);

    public Task<IReadOnlyList<Guid>?> FindWithDescendantsAsync(
        EnvironmentRuntime environment, string table, IReadOnlyCollection<Guid> roots, int most, DataversePurpose purpose, CancellationToken cancellationToken) =>
        real.FindWithDescendantsAsync(environment, table, roots, most, purpose, cancellationToken);

    public Task<IReadOnlyList<RolePrivilege>> ReadRolePrivilegesAsync(EnvironmentRuntime environment, Guid roleId, DataversePurpose purpose, CancellationToken cancellationToken) =>
        real.ReadRolePrivilegesAsync(environment, roleId, purpose, cancellationToken);

    public Task<bool> HasEnabledUserAsync(EnvironmentRuntime environment, Guid objectId, CancellationToken cancellationToken) =>
        real.HasEnabledUserAsync(environment, objectId, cancellationToken);

    public Task<IReadOnlyList<Guid>> FindRootRolesAsync(EnvironmentRuntime environment, Guid objectId, CancellationToken cancellationToken) =>
        real.FindRootRolesAsync(environment, objectId, cancellationToken);
}

internal sealed record Answer(HttpStatusCode Status, JsonElement Body, TimeSpan? RetryAfter)
{
    public string Code => Body.GetProperty("code").GetString()!;

    public string Reference => Body.GetProperty("reference").GetString()!;
}

/// <summary>Keeps what staff would see of refused calls.</summary>
internal sealed class ListedRefusals : IRequestJournal
{
    private readonly ConcurrentQueue<(RefusalReason Reason, string? Detail)> _refusals = new();

    public IReadOnlyCollection<(RefusalReason Reason, string? Detail)> Refusals => _refusals;

    public void Completed(CallState call, int? status, string? code, Exception? error) { }

    public void Refused(SiteRuntime? site, string reference, RefusalReason reason, string? detail, IPAddress? address, string? caller = null) => _refusals.Enqueue((reason, detail));

    public void StreamLost(CallState call, ErrorCode code, RowReference? record, string reason) { }
}

/// <summary>A table with change tracking as Dataverse has it: a first read of everything, then what has changed since a position, and positions that expire.</summary>
internal sealed class TrackedTable(int pageSize)
{
    private readonly Lock _lock = new();
    private readonly SortedDictionary<Guid, (int Version, string? Title)> _rows = [];
    private int _version;
    private int _oldest;

    /// <summary>Position of every question so far.</summary>
    public List<string?> Questions { get; } = [];

    /// <summary>Runs before each answer, for example to change rows while they are read or to fail.</summary>
    public Action<string?> Before { get; set; } = _ => { };

    public IReadOnlyDictionary<Guid, string> Rows
    {
        get
        {
            lock (_lock) return _rows.Where(row => row.Value.Title is not null).ToDictionary(row => row.Key, row => row.Value.Title!);
        }
    }

    public void Set(int number, string? title)
    {
        lock (_lock) _rows[IdOf(number)] = (++_version, title);
    }

    /// <summary>Every position so far is too old.</summary>
    public void Expire()
    {
        lock (_lock) _oldest = ++_version;
    }

    /// <summary>Only older positions expire. The data and the current marker stay unchanged.</summary>
    public void ExpireBeforeCurrent()
    {
        lock (_lock) _oldest = _version;
    }

    private static Guid IdOf(int number) => new(number, 0, 0, new byte[8]);

    private static int NumberOf(Guid id) => BitConverter.ToInt32(id.ToByteArray());

    public ChangePage Read(string? marker)
    {
        Before(marker);
        lock (_lock)
        {
            Questions.Add(marker);
            // {first version that counts}:{version at the start of the reading}:{last row that was given}
            var parts = (marker ?? $"0:{_version}:0").Split(':').Select(part => int.Parse(part, CultureInfo.InvariantCulture)).ToArray();
            var (since, until, last) = parts is [var from, var to, var row] ? (from, to, row) : (parts[0], _version, 0);
            if (marker is not null && (parts.Length == 3 ? until : since) < _oldest) return new ChangePage([], [], null, false, true);
            var changed = _rows.Where(entry => entry.Value.Version > since && entry.Key.CompareTo(IdOf(last)) > 0 && (since > 0 || entry.Value.Title is not null)).ToList();
            var page = changed.Take(pageSize).ToList();
            var hasMore = page.Count < changed.Count;
            return new ChangePage(
                [.. page.Where(entry => entry.Value.Title is not null).Select(entry => new Row("smp_case", entry.Key, new Dictionary<string, object?> { ["smp_title"] = entry.Value.Title, ["@version"] = $"{entry.Value.Version}" }))],
                [.. page.Where(entry => entry.Value.Title is null).Select(entry => entry.Key)],
                hasMore ? $"{since}:{until}:{NumberOf(page[^1].Key)}" : $"{until}", hasMore, false);
        }
    }
}
