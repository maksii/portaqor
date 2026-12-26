using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>Events that reach the product as separate programs, on a PostgreSQL server of their own that writes safely and can be killed.</summary>
public sealed class HookProcessTests(HookProcessTests.World world) : IClassFixture<HookProcessTests.World>, IDisposable
{
    private const string Key = "erp-key-0123456789-0123456789-0123456789";

    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(30) };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _http.Dispose();

    [Fact]
    public async Task An_event_that_was_accepted_survives_the_end_of_the_product_and_of_PostgreSQL()
    {
        var accepted = new ConcurrentDictionary<string, string>();
        for (var round = 1; round <= 3; round++)
        {
            await using var host = await world.StartAsync();
            using var ending = new CancellationTokenSource();
            var senders = Enumerable.Range(0, 8).Select(sender => SendUntilTheEndAsync(host, $"crash-{round}-{sender}", ending.Token)).ToList();
            var before = accepted.Count;
            await Eventually.TrueAsync(() => accepted.Count >= before + 30, TimeSpan.FromSeconds(30));

            // Both end in the middle of the traffic, without a chance to finish anything.
            var database = world.Server.KillAsync();
            await host.KillAsync();
            await database;
            await ending.CancelAsync();
            await Task.WhenAll(senders);
            await world.Server.StartAgainAsync();

            var stored = await world.StoredAsync("crash-");
            Assert.All(accepted, entry => Assert.Equal(entry.Value, stored[entry.Key]));
        }

        // The next start does all that waited. A job that a program held when it ended comes back after its lease, which is longer than this test.
        await using var next = await world.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(0, await world.CountAsync("SELECT count(*) FROM portaqor.job WHERE state = 'queued'")), TimeSpan.FromMinutes(2));
        Assert.Equal(0, await world.CountAsync("SELECT count(*) FROM portaqor.job WHERE state NOT IN ('running', 'succeeded')"));
        // Each of three programs ran at most eight jobs when it ended.
        Assert.InRange(await world.CountAsync("SELECT count(*) FROM portaqor.job WHERE state = 'running'"), 0, 3 * 8);

        // A sender that never saw the answer can ask again.
        var (id, reference) = accepted.First();
        var again = await SendAsync(next, id, Token);
        Assert.Equal((HttpStatusCode.Accepted, reference), again);
        // Event and job were stored together or not at all.
        Assert.Equal(await world.CountAsync("SELECT count(*) FROM portaqor.incoming_event"), await world.CountAsync("SELECT count(*) FROM portaqor.job"));

        async Task SendUntilTheEndAsync(ProductProcess host, string name, CancellationToken cancellationToken)
        {
            for (var number = 0; !cancellationToken.IsCancellationRequested; number++)
            {
                try
                {
                    var (status, given) = await SendAsync(host, $"{name}-{number}", cancellationToken);
                    if (status is HttpStatusCode.Accepted) accepted[$"{name}-{number}"] = given!;
                    // Not as fast as possible: on a busy machine the end takes long, and all of this has to run afterwards.
                    await Task.Delay(50, cancellationToken);
                }
                catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    [Fact]
    public async Task Two_programs_that_get_an_event_at_the_same_moment_store_it_once()
    {
        await using var first = await world.StartAsync();
        await using var second = await world.StartAsync();

        for (var number = 0; number < 20; number++)
        {
            var id = $"twice-{number}";
            var answers = await Task.WhenAll(((ProductProcess[])[first, second, first, second]).Select(host => SendAsync(host, id, Token)));

            Assert.All(answers, answer => Assert.Equal(HttpStatusCode.Accepted, answer.Status));
            Assert.Single(answers.Select(answer => answer.Reference).Distinct());
        }

        Assert.Equal(20, (await world.StoredAsync("twice-")).Count);
        Assert.Equal(await world.CountAsync("SELECT count(*) FROM portaqor.incoming_event"), await world.CountAsync("SELECT count(*) FROM portaqor.job"));
    }

    private async Task<(HttpStatusCode Status, string? Reference)> SendAsync(ProductProcess host, string id, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host.Url, "/v1/hooks/erp/order")) { Content = JsonContent.Create(new { id }), Headers = { { "X-Key", Key } } };
        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return (response.StatusCode, body.GetProperty("reference").GetString());
    }

    /// <summary>What the programs of all tests here share.</summary>
    public sealed class World : IAsyncLifetime
    {
        private readonly FakePortal _portal = new();
        private readonly string _key = Path.Combine(Path.GetTempPath(), $"portaqor-hook-{Guid.NewGuid():N}.pem");
        private FakeDataverse _dataverse = null!;
        private string _database = null!;
        private Dictionary<string, string?> _settings = null!;

        public PostgresServer Server { get; private set; } = null!;

        public async ValueTask InitializeAsync()
        {
            Server = await PostgresServer.StartAsync("rift", durable: true);
            _database = await Server.CreateDatabaseAsync();
            using (var database = new TestDatabase(_database)) await new Migrator(database.Database, TimeProvider.System).RunAsync(Migration.All, null, _ => { }, CancellationToken.None);
            await _portal.StartAsync();
            _dataverse = await new FakeDataverse("main").StartAsync();
            var site = _dataverse.Site("customers", DataModel.Standard);
            foreach (var name in (string[])["pages", "jobs"])
                _dataverse.Application(name, _dataverse.AddRole($"Portaqor {name}").Grant(Rights.All, [.. _dataverse.Tables.Keys]).GrantServiceUser());
            await File.WriteAllTextAsync(_key, _portal.Key.CertificatePem());
            _settings = new()
            {
                ["ConnectionStrings:Portaqor"] = _database, ["Portaqor:Proxy:None"] = "true",
                ["Portaqor:Dataverse:Url"] = _dataverse.Url.GetLeftPart(UriPartial.Authority), ["Test:Pages"] = _dataverse.Token("pages"), ["Test:Jobs"] = _dataverse.Token("jobs"),
                ["Portaqor:Site:Name"] = "customers", ["Portaqor:Site:WebsiteId"] = site.WebsiteId.ToString("D"), ["Portaqor:Site:PermissionModel"] = "Standard",
                ["Portaqor:Site:Issuer"] = _portal.Issuer, ["Portaqor:Site:Origin"] = _portal.Url.GetLeftPart(UriPartial.Authority), ["Portaqor:Site:ClientId"] = _portal.ClientId,
                ["Portaqor:Site:PublicKeys:0"] = _key,
                ["Portaqor:Callers:erp:KeyHashes"] = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key)))}",
            };
        }

        public Task<ProductProcess> StartAsync()
        {
            // …/bin/Debug/net11.0: the program is built next to the tests with the same configuration.
            var output = new DirectoryInfo(AppContext.BaseDirectory);
            return ProductProcess.StartAsync(Repository.PathOf("tests", "Portaqor.IntegrationTests", "Rift", "HookHost", "bin", output.Parent!.Name, output.Name, "HookHost.dll"), _settings);
        }

        /// <summary>The events whose ID begins with a text, and the reference of the job of each.</summary>
        public async Task<Dictionary<string, string>> StoredAsync(string start)
        {
            await using var connection = await OpenAsync();
            await using var command = new NpgsqlCommand("SELECT e.event_id, j.reference FROM portaqor.incoming_event e JOIN portaqor.job j ON j.id = e.job_id WHERE starts_with(e.event_id, $1)", connection)
            {
                Parameters = { new() { Value = start } },
            };
            await using var reader = await command.ExecuteReaderAsync();
            var found = new Dictionary<string, string>();
            while (await reader.ReadAsync()) found.Add(reader.GetString(0), reader.GetString(1));
            return found;
        }

        public async Task<long> CountAsync(string sql)
        {
            await using var connection = await OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            return (long)(await command.ExecuteScalarAsync())!;
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            if (_dataverse is not null) await _dataverse.DisposeAsync();
            await _portal.DisposeAsync();
            File.Delete(_key);
        }

        private async Task<NpgsqlConnection> OpenAsync()
        {
            var connection = new NpgsqlConnection(_database + ";Pooling=false");
            await connection.OpenAsync();
            return connection;
        }
    }
}
