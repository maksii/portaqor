using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>Whole processes of the product that are killed or frozen at a known point of a job. Another one finishes the job.</summary>
public sealed class ProcessTests(PostgresFixture postgres)
{
    [Fact]
    public async Task A_job_survives_a_process_that_only_accepted_it()
    {
        await using var world = await HostWorld.StartAsync(postgres);
        await using var first = await world.StartHostAsync(roles: "Api");
        var job = await world.StartJobAsync(first);
        await first.KillAsync();
        Assert.Equal("queued", await world.StateAsync(job));
        await using var second = await world.StartHostAsync();
        await world.WaitForAsync(job, "succeeded");
    }

    [Theory]
    [InlineData("effect", 2, 2)]
    [InlineData("saved", 1, 2)]
    [InlineData("end", 1, 2)]
    public async Task A_killed_process_loses_no_job_and_repeats_no_finished_step(string point, int calls, int attempts)
    {
        await using var world = await HostWorld.StartAsync(postgres);
        await using var first = await world.StartHostAsync();
        // The answer to this point never comes, so the process stands there when it is killed.
        world.Hold(point, attempt: 1);
        var job = await world.StartJobAsync(first);
        await world.ReachedAsync(point, attempt: 1);
        await using var second = await world.StartHostAsync();
        await first.KillAsync();
        await world.LostAsync(job);
        await world.WaitForAsync(job, "succeeded");

        // The service saw the same key each time, and has one effect.
        var keys = world.Service.Requests.Where(request => request.Address == "/effect").Select(request => request.Headers["Idempotency-Key"]).ToList();
        Assert.Equal(calls, keys.Count);
        Assert.Equal([$"{job:D}/effect"], keys.Distinct());
        Assert.Equal(1, world.Service.Effects);
        Assert.Equal($"succeeded {attempts} 1", await world.ScalarAsync("SELECT concat_ws(' ', state, attempt, failures) FROM portaqor.job"));
        Assert.Equal("started worker_lost started succeeded", await world.ScalarAsync("SELECT string_agg(kind, ' ' ORDER BY seq) FROM portaqor.job_timeline"));
    }

    [Theory]
    [InlineData("once found", "succeeded", "found")]
    [InlineData("once delayed", "succeeded", "found")]
    [InlineData("once", "failed", "outcome_unknown")]
    public async Task A_killed_process_does_not_start_work_in_another_system_twice(string text, string state, string end)
    {
        await using var world = await HostWorld.StartAsync(postgres);
        await using var first = await world.StartHostAsync();
        // The other system has done the work, and the process dies before it stores that.
        world.Hold("effect", attempt: 1);
        var job = await world.StartJobAsync(first, text: text);
        await world.ReachedAsync("effect", attempt: 1);
        await using var second = await world.StartHostAsync();
        await first.KillAsync();
        if (text == "once delayed")
        {
            // The test host uses a short lease. Reproduce the time spent waiting for a full production lease.
            Assert.Equal("ship/started", await world.ScalarAsync("""
                UPDATE portaqor.job_step SET finished_at = now() - interval '65 seconds'
                 WHERE job_id = $1 AND name = 'ship/started' RETURNING name
                """, job));
        }
        await world.LostAsync(job);
        await world.WaitForAsync(job, state);

        Assert.Equal(1, world.Service.Requests.Count(request => request.Address == "/effect"));
        Assert.Contains("confirm 2", world.Points);
        if (text == "once delayed") Assert.Equal(2, world.Points.Count(point => point == "confirm 2"));
        Assert.Equal(end, await world.ScalarAsync("SELECT COALESCE(error_code, result->>'text') FROM portaqor.job"));
    }

    [Fact]
    public async Task A_process_that_wakes_up_after_its_lease_changes_nothing()
    {
        await using var world = await HostWorld.StartAsync(postgres);
        await using var first = await world.StartHostAsync();
        var release = world.Hold("effect", attempt: 1);
        var job = await world.StartJobAsync(first);
        await world.ReachedAsync("effect", attempt: 1);
        await using var second = await world.StartHostAsync();
        first.Freeze();
        await world.LostAsync(job);
        await world.WaitForAsync(job, "succeeded");
        var before = await world.ScalarAsync("SELECT j::text FROM portaqor.job j");

        // The outside call returns now, and the handler wants to save its step.
        release.SetResult();
        first.Resume();
        await Eventually.TrueAsync(() => world.Points.Any(point => point.StartsWith("JobLostException", StringComparison.Ordinal) || point.StartsWith("TaskCanceledException", StringComparison.Ordinal)
            || point.StartsWith("OperationCanceledException", StringComparison.Ordinal)), what: "the end of the first handler");
        await Task.Delay(1500, JobLab.Token);
        Assert.Equal(before, await world.ScalarAsync("SELECT j::text FROM portaqor.job j"));
        Assert.Equal("effect 2 last 2", await world.ScalarAsync("SELECT string_agg(name || ' ' || attempt, ' ' ORDER BY finished_at) FROM portaqor.job_step"));
        Assert.Equal("started worker_lost started succeeded", await world.ScalarAsync("SELECT string_agg(kind, ' ' ORDER BY seq) FROM portaqor.job_timeline"));
        Assert.DoesNotContain("saved 1", world.Points);
        // The old process goes on with other jobs.
        await second.StopAsync();
        world.Service.Script.Clear();
        await world.WaitForAsync(await world.StartJobAsync(first), "succeeded");
    }

    [Fact]
    public async Task A_stop_signal_gives_all_jobs_back_in_time()
    {
        await using var world = await HostWorld.StartAsync(postgres);
        await using var first = await world.StartHostAsync();
        world.Hold("saved", attempt: 1);
        var jobs = new List<Guid>();
        for (var number = 0; number < 8; number++) jobs.Add(await world.StartJobAsync(first, Guid.NewGuid()));
        await Eventually.TrueAsync(() => world.Points.Count(point => point == "saved 1") == 8, what: "eight running jobs");
        await using var second = await world.StartHostAsync();
        var watch = Stopwatch.StartNew();
        first.SignalStop();
        foreach (var job in jobs) await world.WaitForAsync(job, "succeeded", TimeSpan.FromSeconds(3));
        Assert.Equal(0, await first.WaitForExitAsync(TimeSpan.FromSeconds(30)));
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(30));
        Assert.Equal("0 2", await world.ScalarAsync("SELECT concat_ws(' ', max(failures), max(attempt)) FROM portaqor.job"));
        Assert.Equal(8, world.Service.Effects);
    }
}

/// <summary>The same with the times that the product really has. It takes more than a minute, so it runs beside the others.</summary>
public sealed class RealTimeTests(PostgresFixture postgres)
{
    [Fact]
    public async Task After_a_killed_process_its_job_continues_within_ninety_seconds()
    {
        await using var world = await HostWorld.StartAsync(postgres);
        await using var first = await world.StartHostAsync(shortTimes: false);
        world.Hold("begin", attempt: 1);
        var job = await world.StartJobAsync(first);
        await world.ReachedAsync("begin", attempt: 1);
        await using var second = await world.StartHostAsync(shortTimes: false);
        // The second one has to be connected for a minute before it may say that the first is lost.
        await Task.Delay(TimeSpan.FromSeconds(5), JobLab.Token);
        var watch = Stopwatch.StartNew();
        await first.KillAsync();
        try
        {
            await world.ReachedAsync("begin", attempt: 2, TimeSpan.FromSeconds(90));
        }
        catch (Exception)
        {
            foreach (var line in second.Output) TestContext.Current.TestOutputHelper?.WriteLine(line);
            throw;
        }

        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(90));
        await world.WaitForAsync(job, "succeeded");
    }
}

/// <summary>What the processes need: a database, a Dataverse, a portal and the outside service.</summary>
internal sealed class HostWorld : IAsyncDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false });
    private readonly string _folder = Directory.CreateTempSubdirectory("pq-tests-").FullName;
    private NpgsqlDataSource _database;
    private readonly FakeDataverse _dataverse;
    private readonly PowerPagesSite _site;
    private readonly FakePortal _portal;

    private HostWorld(string database, FakeDataverse dataverse, FakePortal portal, FakeService service)
    {
        ConnectionString = database;
        _database = NpgsqlDataSource.Create(database);
        (_dataverse, _portal, Service) = (dataverse, portal, service);
        _site = dataverse.Site("customers", DataModel.Standard);
        var role = dataverse.AddRole("Portaqor").Grant(Rights.All, [.. dataverse.Tables.Keys]).GrantServiceUser();
        dataverse.Application("pages", role);
        dataverse.Application("jobs", role);
        File.WriteAllText(Path.Combine(_folder, "customers.pem"), portal.Key.CertificatePem());
    }

    /// <summary>The database of the hosts that start from now on.</summary>
    public string ConnectionString { get; private set; }

    /// <summary>Hosts that start from now on are paused, as after a restore.</summary>
    public bool Paused { get; set; }

    /// <summary>The connection of the test to the database, and of the hosts that start from now on.</summary>
    public async Task UseDatabaseAsync(string connection)
    {
        await _database.DisposeAsync();
        (ConnectionString, _database) = (connection, NpgsqlDataSource.Create(connection));
    }

    public FakeService Service { get; }

    /// <summary>Point and attempt of everything that jobs told the service.</summary>
    public IReadOnlyList<string> Points =>
        [.. Service.Requests.Where(request => request.Address.StartsWith("/at/", StringComparison.Ordinal)).Select(request => request.Address["/at/".Length..].Replace("?attempt=", " ", StringComparison.Ordinal))];

    /// <param name="postgres">Where the database is made.</param>
    /// <param name="database">A database that the test prepared, instead of one with the newest schema.</param>
    public static async Task<HostWorld> StartAsync(PostgresFixture postgres, string? database = null) =>
        new(database ?? await Schema.CreateDatabaseAsync(postgres), await new FakeDataverse("main").StartAsync(), await new FakePortal().StartAsync(), await FakeService.StartAsync());

    /// <summary>Port of the server, for a <see cref="CutConnection"/> in front of it.</summary>
    public int DatabasePort => new NpgsqlConnectionStringBuilder(ConnectionString).Port;

    /// <param name="shortTimes">Leases and pauses of a few seconds instead of those of the product.</param>
    /// <param name="roles">The roles of the instance, or both.</param>
    /// <param name="build">The build of the host: <c>JobHost</c>, or <c>JobHostNext</c>, which is the same program one version later.</param>
    /// <param name="arguments">A command instead of serving. The process then ends by itself.</param>
    public Task<ProductProcess> StartHostAsync(bool shortTimes = true, string? roles = null, string build = "JobHost", params string[] arguments) =>
        StartHostAsync(shortTimes, roles, build, arguments, (_, _) => { });

    /// <summary>The same with another way to PostgreSQL or more settings, for example through a <see cref="CutConnection"/>.</summary>
    public Task<ProductProcess> StartHostAsync(Action<Dictionary<string, string?>, NpgsqlConnectionStringBuilder> change, string? roles = null) =>
        StartHostAsync(shortTimes: true, roles, "JobHost", [], change);

    private Task<ProductProcess> StartHostAsync(bool shortTimes, string? roles, string build, string[] arguments, Action<Dictionary<string, string?>, NpgsqlConnectionStringBuilder> change)
    {
        const string Site = "Portaqor:Sites:customers";
        var connection = new NpgsqlConnectionStringBuilder(ConnectionString);
        var settings = new Dictionary<string, string?>
        {
            ["Portaqor:Proxy:None"] = "true",
            ["Portaqor:Paused"] = Paused ? "true" : "false",
            ["Portaqor:Environments:main:Url"] = _dataverse.Url.GetLeftPart(UriPartial.Authority),
            ["Portaqor:Environments:main:Primary"] = "true",
            ["Portaqor:Workers:Count"] = "12",
            ["Portaqor:Workers:Roles:0"] = roles,
            [$"{Site}:Environment"] = "main",
            [$"{Site}:WebsiteId"] = _site.WebsiteId.ToString("D"),
            [$"{Site}:PermissionModel"] = "Standard",
            [$"{Site}:Issuer"] = _portal.Issuer,
            [$"{Site}:Origin"] = _portal.Url.GetLeftPart(UriPartial.Authority),
            [$"{Site}:ClientId"] = _portal.ClientId,
            [$"{Site}:PublicKeys:0"] = Path.Combine(_folder, "customers.pem"),
            ["JobHost:ShortTimes"] = shortTimes ? "true" : "false",
            ["JobHost:Service"] = Service.Url.AbsoluteUri,
            ["JobHost:PagesToken"] = _dataverse.Token("pages"),
            ["JobHost:JobsToken"] = _dataverse.Token("jobs"),
        };
        change(settings, connection);
        settings["ConnectionStrings:Portaqor"] = connection.ConnectionString;
        // …/bin/Debug/net11.0: the host is built next to the tests with the same configuration.
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        return ProductProcess.StartAsync(
            Repository.PathOf("tests", "Portaqor.IntegrationTests", "Traverse", build, "bin", output.Parent!.Name, output.Name, $"Portaqor.{build}.dll"), settings,
            arguments, ready: arguments.Length == 0 ? "/health/ready" : null);
    }

    /// <summary>Starts a job as a page does.</summary>
    public async Task<Guid> StartJobAsync(ProductProcess host, Guid? contact = null, string text = "x")
    {
        var id = contact ?? Guid.NewGuid();
        if (_dataverse.Find("contact", id) is null) _dataverse.Add("contact", id, new { firstname = "Test", lastname = "Person", emailaddress1 = $"{id:N}@example.com" });
        using var answer = await PostAsync(host, "/v1/customers/jobs/script", new { text }, id);
        return (await answer.Content.ReadFromJsonAsync<JsonElement>(JobLab.Token)).GetProperty("id").GetGuid();
    }

    /// <summary>Answers a job that waits, as a page does.</summary>
    public async Task SendAnswerAsync(ProductProcess host, Guid job, Guid contact)
    {
        using var answer = await PostAsync(host, $"/v1/customers/jobs/{job:D}/input", new { name = "answer", value = new { yes = true } }, contact);
    }

    private async Task<HttpResponseMessage> PostAsync(ProductProcess host, string path, object body, Guid contact)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host.Url, path)) { Content = JsonContent.Create(body) };
        request.Headers.Add("Origin", _portal.Url.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("Portaqor-Client", "1.0.0");
        request.Headers.Add("Idempotency-Key", PageWorld.NewKey());
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _portal.Token(contact));
        var answer = await _http.SendAsync(request, JobLab.Token);
        Assert.Equal(202, (int)answer.StatusCode);
        return answer;
    }

    /// <summary>An attempt that reaches this point stands there until the test lets it go.</summary>
    public TaskCompletionSource Hold(string point, int attempt)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Service.Script.Always(Reply.Until(release.Task), request => request.Address == $"/at/{point}?attempt={attempt}");
        return release;
    }

    public Task ReachedAsync(string point, int attempt, TimeSpan? within = null) =>
        Eventually.TrueAsync(() => Points.Contains($"{point} {attempt}"), within, $"{point} of attempt {attempt}");

    public async Task<string?> ScalarAsync(string sql, params object[] values)
    {
        await using var command = _database.CreateCommand(sql);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return await command.ExecuteScalarAsync(JobLab.Token) as string;
    }

    public Task<string?> StateAsync(Guid job) => ScalarAsync("SELECT state FROM portaqor.job WHERE id = $1", job);

    public Task WaitForAsync(Guid job, string state, TimeSpan? within = null) => Eventually.PassesAsync(async () => Assert.Equal(state, await StateAsync(job)), within);

    /// <summary>Waits for the entry of the timeline. The state after it can be over before somebody looks.</summary>
    public Task LostAsync(Guid job) => Eventually.TrueAsync(
        async () => await ScalarAsync("SELECT kind FROM portaqor.job_timeline WHERE job_id = $1 AND kind = 'worker_lost'", job) is not null, what: "the lost worker");

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _database.DisposeAsync();
        await Service.DisposeAsync();
        await _portal.DisposeAsync();
        await _dataverse.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }
}
