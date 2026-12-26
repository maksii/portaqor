using System.Diagnostics;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>A catch-up in a whole process that is killed between two pages. Another one goes on from the saved position.</summary>
public sealed class CatchUpProcessTests(PostgresFixture postgres)
{
    [Fact]
    public async Task A_process_that_is_killed_between_two_pages_repeats_one_page_and_loses_no_change()
    {
        await using var hosts = await CatchUpHosts.StartAsync(await Schema.CreateDatabaseAsync(postgres));
        await using var first = await hosts.StartHostAsync(shortTimes: true);
        var release = hosts.Hold("case-3", attempt: 1);
        await hosts.RunCatchUpAsync();
        await hosts.ReachedAsync("case-3", attempt: 1);
        // The position after the first page is saved, the one after the second page is not.
        await using var second = await hosts.StartHostAsync(shortTimes: true);

        await first.KillAsync();
        release.SetResult();
        // A row of the first page changes while nobody reads: the next run has to bring it.
        hosts.Change("case-1", "case-1-changed");
        await hosts.SucceededAsync(1);

        Assert.Equal(["1:case-1,case-2", "1:case-3,case-4", "2:case-3,case-4", "2:case-5,case-6"], hosts.Pages);
        await hosts.RunCatchUpAsync();
        await hosts.SucceededAsync(2);
        Assert.Equal("1:case-1-changed", hosts.Pages[^1]);
    }
}

/// <summary>
/// What a catch-up does while PostgreSQL stands still for a minute, with the times that the product really has, so the minute is longer than
/// the lease of 40 seconds.
/// </summary>
public sealed class CatchUpStandstillTests
{
    private static readonly TimeSpan Standstill = TimeSpan.FromSeconds(60);

    [Theory]
    // The handler ends while PostgreSQL does not answer, so the position of its page cannot be saved.
    [InlineData(true)]
    // The handler works through the whole standstill, and the lease ends on the way.
    [InlineData(false)]
    public async Task A_catch_up_goes_on_at_once_after_a_minute_without_PostgreSQL(bool handlerEndsDuringIt)
    {
        await using var server = await PostgresServer.StartAsync("r2limits");
        var database = await server.CreateDatabaseAsync();
        await CatchUpHosts.MigrateAsync(database);
        await using var hosts = await CatchUpHosts.StartAsync(database);
        await using var first = await hosts.StartHostAsync(shortTimes: false);
        await using var second = await hosts.StartHostAsync(shortTimes: false);
        var release = hosts.Hold("case-3", attempt: 1);
        await hosts.RunCatchUpAsync();
        await hosts.ReachedAsync("case-3", attempt: 1);

        await server.PauseAsync();
        var watch = Stopwatch.StartNew();
        try
        {
            if (handlerEndsDuringIt) release.SetResult();
            await Task.Delay(Standstill, TestContext.Current.CancellationToken);
        }
        finally
        {
            await server.UnpauseAsync();
        }

        var since = Stopwatch.StartNew();
        await hosts.SucceededAsync(1);
        var after = since.Elapsed;
        TestContext.Current.TestOutputHelper?.WriteLine($"Done {after.TotalSeconds:0.0} s after the standstill of {watch.Elapsed.TotalSeconds - after.TotalSeconds:0} s.");
        release.TrySetResult();

        // A pause before the next attempt is at most 6 seconds. A sweep would come only after a minute.
        Assert.InRange(after, TimeSpan.Zero, TimeSpan.FromSeconds(20));
        Assert.Equal("0", await hosts.ScalarAsync("SELECT failures::text FROM portaqor.job"));
        // At least once: the page that was open is read again, and every page reaches the handler.
        Assert.Equal(["case-1,case-2", "case-3,case-4", "case-5,case-6"], hosts.Pages.Select(page => page[(page.IndexOf(':') + 1)..]).Distinct());
    }
}

/// <summary>Processes with one catch-up over six rows in pages of two, and the service that its handler tells each page.</summary>
internal sealed class CatchUpHosts : IAsyncDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("pq-tests-").FullName;
    private readonly Dictionary<string, Guid> _rows = [];
    private readonly NpgsqlDataSource _database;
    private readonly string _connection;
    private readonly FakeDataverse _dataverse;
    private readonly PowerPagesSite _site;
    private readonly FakePortal _portal;
    private readonly FakeService _service;

    private CatchUpHosts(string database, FakeDataverse dataverse, FakePortal portal, FakeService service)
    {
        (_connection, _dataverse, _portal, _service) = (database, dataverse, portal, service);
        _database = NpgsqlDataSource.Create(database);
        dataverse.Table("smp_Case", table => table.ChangeTracking(), name: "smp_Title");
        for (var number = 1; number <= 6; number++) _rows[$"case-{number}"] = dataverse.Add("smp_case", new { smp_title = $"case-{number}" });
        dataverse.Limits.PageSize = 2;
        _site = dataverse.Site("customers", DataModel.Standard);
        var role = dataverse.AddRole("Portaqor").Grant(Rights.All, [.. dataverse.Tables.Keys]).GrantServiceUser();
        dataverse.Application("pages", role);
        dataverse.Application("jobs", role);
        File.WriteAllText(Path.Combine(_folder, "customers.pem"), portal.Key.CertificatePem());
    }

    /// <summary>Attempt and titles of every page that a handler was given.</summary>
    public IReadOnlyList<string> Pages =>
        [.. _service.Requests.Select(request => request.Address).Where(address => address.StartsWith("/at/", StringComparison.Ordinal))
            .Select(address => address.Split('?')[1].Split('&').Select(part => part.Split('=')).ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1])))
            .Select(query => $"{query["attempt"]}:{query["rows"]}")];

    /// <summary>Puts the tables into the empty database of an own server.</summary>
    public static async Task MigrateAsync(string database)
    {
        using var migrated = new TestDatabase(database);
        await new Portaqor.Storage.Migrator(migrated.Database, TimeProvider.System).RunAsync(Portaqor.Storage.Migration.All, null, _ => { }, CancellationToken.None);
    }

    public static async Task<CatchUpHosts> StartAsync(string database) =>
        new(database, await new FakeDataverse("main").StartAsync(), await new FakePortal().StartAsync(), await FakeService.StartAsync());

    public Task<ProductProcess> StartHostAsync(bool shortTimes)
    {
        const string Site = "Portaqor:Sites:customers";
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Portaqor"] = _connection,
            ["Portaqor:Proxy:None"] = "true",
            ["Portaqor:Environments:main:Url"] = _dataverse.Url.GetLeftPart(UriPartial.Authority),
            ["Portaqor:Environments:main:Primary"] = "true",
            [$"{Site}:Environment"] = "main",
            [$"{Site}:WebsiteId"] = _site.WebsiteId.ToString("D"),
            [$"{Site}:PermissionModel"] = "Standard",
            [$"{Site}:Issuer"] = _portal.Issuer,
            [$"{Site}:Origin"] = _portal.Url.GetLeftPart(UriPartial.Authority),
            [$"{Site}:ClientId"] = _portal.ClientId,
            [$"{Site}:PublicKeys:0"] = Path.Combine(_folder, "customers.pem"),
            ["JobHost:ShortTimes"] = shortTimes ? "true" : "false",
            ["JobHost:Service"] = _service.Url.AbsoluteUri,
            ["JobHost:CatchUp"] = "smp_case",
            ["JobHost:PagesToken"] = _dataverse.Token("pages"),
            ["JobHost:JobsToken"] = _dataverse.Token("jobs"),
        };
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        return ProductProcess.StartAsync(
            Repository.PathOf("tests", "Portaqor.IntegrationTests", "Traverse", "JobHost", "bin", output.Parent!.Name, output.Name, "Portaqor.JobHost.dll"), settings);
    }

    /// <summary>The answer to the page that starts with this title comes when the result is set.</summary>
    public TaskCompletionSource Hold(string first, int attempt)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _service.Script.Always(Reply.Until(release.Task), request => request.Address.StartsWith($"/at/{first}?attempt={attempt}&", StringComparison.Ordinal));
        return release;
    }

    public Task ReachedAsync(string first, int attempt) =>
        Eventually.TrueAsync(
            // A host reads a changed due time of its schedules every 30 seconds.
            () => _service.Requests.Any(request => request.Address.StartsWith($"/at/{first}?attempt={attempt}&", StringComparison.Ordinal)), TimeSpan.FromSeconds(60), $"the page {first}");

    public void Change(string title, string to) => _dataverse.Update("smp_case", _rows[title], new { smp_title = to });

    /// <summary>Makes the schedule due now.</summary>
    public Task RunCatchUpAsync() => Eventually.PassesAsync(async () =>
        Assert.NotNull(await ScalarAsync("UPDATE portaqor.schedule SET next_due_at = now() WHERE name = 'catchup:copy' RETURNING name")));

    public Task SucceededAsync(int jobs) => Eventually.PassesAsync(
        async () => Assert.Equal($"{jobs}", await ScalarAsync("SELECT count(*)::text FROM portaqor.job WHERE state = 'succeeded'")), TimeSpan.FromMinutes(2));

    public async Task<string?> ScalarAsync(string sql)
    {
        await using var command = _database.CreateCommand(sql);
        return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken) as string;
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        await _service.DisposeAsync();
        await _portal.DisposeAsync();
        await _dataverse.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }
}
