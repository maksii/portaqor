using System.Text;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.PageCalls.PageWorld;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>Jobs that pages start. Nobody runs them here.</summary>
public sealed class JobStartTests(PostgresFixture postgres)
{
    private static readonly Dictionary<string, string?> NoWorker = new() { ["Portaqor:Workers:Roles:0"] = "Api", ["Portaqor:Limits:FailedPublicCall"] = "00:00:00.050" };

    private int _botChecks;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public sealed record Input(string Text, string? Captcha = null);

    public sealed class Counter
    {
        internal Action Count { get; init; } = () => { };
    }

    /// <summary>Accepts every code once.</summary>
    public sealed class OnceOnly(Counter counter) : IBotCheck
    {
        private static readonly HashSet<string> Used = [];

        public Task<bool> PassesAsync(string answer, AccessQuestion question, CancellationToken cancellationToken)
        {
            counter.Count();
            lock (Used) return Task.FromResult(answer.StartsWith("good", StringComparison.Ordinal) && Used.Add(answer));
        }
    }

    /// <summary>The last 60 bytes come after two seconds.</summary>
    private sealed class SlowContent : HttpContent
    {
        private readonly HttpContent _content;

        public SlowContent(HttpContent content)
        {
            _content = content;
            Headers.ContentType = content.Headers.ContentType;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            var bytes = await _content.ReadAsByteArrayAsync(Token);
            await stream.WriteAsync(bytes.AsMemory(..^60), Token);
            await stream.FlushAsync(Token);
            await Task.Delay(2000, Token);
            await stream.WriteAsync(bytes.AsMemory(^60..), Token);
        }

        protected override bool TryComputeLength(out long length) => (length = _content.Headers.ContentLength ?? 0) > 0;
    }

    public sealed class AllowAll : IAccessEvaluator
    {
        public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) => Task.FromResult(AccessAnswer.Allow());
    }

    private static void Register(PortaqorBuilder p)
    {
        p.Job<Input, None>("report", version: 3).WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().FromVersion(2, old => old).FromVersion(1, old => old).Handle(RunAsync);
        p.Job<Input, None>("import").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().AcceptsFile(1, ".txt").Handle(RunAsync);
        p.Job<Input, None>("public.import").WithoutRecord("test").Allow(Rule.Custom<AllowAll>()).StartableByPages().AcceptsFile(1, ".txt")
            .Public(new PublicLimits(4, 10, 1000, 1000), input => input.Text).BotCheck<OnceOnly>(input => input.Captcha).Handle(RunAsync);
        p.Job<Input, None>("public.short").WithoutRecord("test").Allow(Rule.Custom<AllowAll>()).StartableByPages().AcceptsFile(1, ".txt")
            .Public(new PublicLimits(4, 1, 1000, 1000), input => input.Text).Handle(RunAsync);
        p.Job<Input, None>("server.only").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(RunAsync);

        static Task<None> RunAsync(JobContext context, Input input, CancellationToken cancellationToken) => Task.FromResult(None.Value);
    }

    private Task<PageWorld> StartAsync(int instances = 1, string? database = null, Dictionary<string, string?>? settings = null) => PageWorld.StartAsync(
        postgres, Register, new(NoWorker.Concat(settings ?? [])), instances: instances, database: database,
        services: services => Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, new Counter { Count = () => Interlocked.Increment(ref _botChecks) }));

    private static Task<long> CountAsync(PageWorld world, string table) => world.QueryAsync<long>($"SELECT count(*) FROM portaqor.{table}");

    [Fact]
    public async Task A_job_starts_once_for_each_key()
    {
        await using var world = await StartAsync(instances: 2);
        var key = NewKey();

        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => world.StartJobAsync(Ada, "report", new Input("x"), key, on: i % 2 == 0 ? world.First : world.Second)));

        Assert.All(answers, answer => Assert.Equal(202, answer.Status));
        var id = Assert.Single(answers.Select(answer => answer.Json.GetProperty("id").GetGuid()).Distinct());
        Assert.Equal(["id"], answers[0].Json.EnumerateObject().Select(member => member.Name));
        Assert.Equal(id, await world.QueryAsync<Guid>("SELECT id FROM portaqor.job"));
        Assert.Equal($"customers report 3 contact {Ada:D}", await world.QueryAsync<string>("SELECT concat_ws(' ', site, job_type, job_version, originator_kind, contact_id) FROM portaqor.job"));
        Assert.Equal(1L, await CountAsync(world, "audit_entry"));

        Assert.Equal("422 key_reused", (await world.StartJobAsync(Ada, "report", new Input("y"), key)).Outcome);
        Assert.Equal("400 invalid", (await world.StartJobAsync(Ada, "report", new Input("x"), "short")).Outcome);
        Assert.Equal("403 denied", (await world.StartJobAsync(Ada, "server.only", new Input("x"))).Outcome);
        world.Access.Refused[Ada] = true;
        Assert.Equal("403 denied", (await world.StartJobAsync(Ada, "report", new Input("x"), key)).Outcome);
        Assert.Equal(1L, await CountAsync(world, "job"));
    }

    [Fact]
    public async Task Recovering_a_start_rechecks_access_before_returning_its_id()
    {
        await using var world = await StartAsync(instances: 2);
        var key = NewKey();
        Assert.Equal(202, (await world.StartJobAsync(Ada, "report", new Input("one"), key)).Status);
        world.Access.Refused[Ada] = true;
        using var client = world.Client(Ada, on: world.Second);
        client.DefaultRequestHeaders.Add("Idempotency-Key", key);
        using var body = new StringContent("{}", Encoding.UTF8, "application/json");
        var answer = await PageAnswer.ReadAsync(await client.PostAsync(new Uri("/v1/customers/job-starts/report", UriKind.Relative), body, Token));
        Assert.Equal("403 denied", answer.Outcome);
        Assert.Equal(1L, await CountAsync(world, "job"));
    }

    [Fact]
    public async Task A_started_job_can_be_read_at_once_on_another_instance()
    {
        await using var world = await StartAsync(instances: 2);
        using var ada = world.Client(Ada, on: world.Second);
        using var ben = world.Client(Ben, on: world.Second);
        for (var i = 0; i < 20; i++)
        {
            var started = await world.StartJobAsync(Ada, "report", new Input($"{i}"));
            var address = new Uri($"/v1/customers/jobs/{started.Json.GetProperty("id").GetGuid()}", UriKind.Relative);
            var job = await PageAnswer.ReadAsync(await ada.GetAsync(address, Token));

            Assert.Equal((200, "queued"), (job.Status, job.Json.GetProperty("state").GetString()));
            Assert.Equal("403 denied", (await PageAnswer.ReadAsync(await ben.GetAsync(address, Token))).Outcome);
        }
    }

    [Fact]
    public async Task Too_many_unfinished_jobs_are_limited_and_the_key_stays_free()
    {
        await using var world = await StartAsync(settings: new() { ["Portaqor:Workers:UnfinishedPerContact"] = "3" });
        var started = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => world.StartJobAsync(Ada, "report", new Input("x"))));

        Assert.Equal((3, 5), (started.Count(answer => answer.Status == 202), started.Count(answer => answer.Outcome == "429 limited")));
        Assert.All(started.Where(answer => answer.Status == 429), answer => Assert.NotNull(answer.RetryAfter));
        Assert.Equal((3L, 3L, 3L), (await CountAsync(world, "job"), await CountAsync(world, "request_key"), await CountAsync(world, "audit_entry")));
        Assert.Equal(202, (await world.StartJobAsync(Ben, "report", new Input("x"))).Status);
    }

    [Fact]
    public async Task The_file_of_a_job_is_part_of_its_content_and_an_unused_one_is_deleted()
    {
        await using var world = await StartAsync();
        var key = NewKey();
        var hello = Encoding.UTF8.GetBytes("hello");

        var first = await world.StartJobAsync(Ada, "import", new Input("x"), key, file: ("a.txt", hello));
        var second = await world.StartJobAsync(Ada, "import", new Input("x"), key, file: ("a.txt", hello));
        var other = await world.StartJobAsync(Ada, "import", new Input("x"), key, file: ("a.txt", Encoding.UTF8.GetBytes("hellO")));
        var renamed = await world.StartJobAsync(Ada, "import", new Input("x"), key, file: ("renamed.txt", hello));

        Assert.Equal((202, 202, "422 key_reused"), (first.Status, second.Status, other.Outcome));
        Assert.Equal("422 key_reused", renamed.Outcome);
        Assert.Equal(first.Text, second.Text);
        Assert.Equal("400 invalid", (await world.StartJobAsync(Ada, "import", new Input("x"))).Outcome);
        world.Access.Refused[Ben] = true;
        Assert.Equal("403 denied", (await world.StartJobAsync(Ben, "import", new Input("x"), file: ("a.txt", hello))).Outcome);
        Assert.Equal(first.Json.GetProperty("id").GetGuid(), await world.QueryAsync<Guid>("SELECT id FROM portaqor.job WHERE file_id = (SELECT id FROM portaqor.temporary_file)"));
    }

    [Fact]
    public async Task A_visitor_who_lost_the_answer_gets_his_job_without_another_check()
    {
        await using var world = await StartAsync();
        var key = NewKey();
        var input = new Input("x", $"good-{Guid.NewGuid()}");
        var hello = Encoding.UTF8.GetBytes("hello");

        var first = await world.StartJobAsync(null, "public.import", input, key, file: ("a.txt", hello));
        var second = await world.StartJobAsync(null, "public.import", input, key, file: ("a.txt", hello));
        var other = await world.StartJobAsync(null, "public.import", input, key, file: ("a.txt", Encoding.UTF8.GetBytes("hellO")));
        var renamed = await world.StartJobAsync(null, "public.import", input, key, file: ("renamed.txt", hello));

        Assert.Equal((202, 202, "422 key_reused"), (first.Status, second.Status, other.Outcome));
        Assert.Equal((202, first.Text), (renamed.Status, renamed.Text));
        Assert.Equal((first.Text, 1), (second.Text, _botChecks));
        // The key opens the job later. Only its hash is stored.
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(key)));
        Assert.Equal(1L, await world.QueryAsync<long>($"SELECT count(*) FROM portaqor.job WHERE is_public AND public_key_hash = decode('{hash}', 'hex')"));
        Assert.Equal(1L, await CountAsync(world, "temporary_file"));

        // A refused start leaves neither a job nor a key nor a file.
        Assert.Equal("403 denied", (await world.StartJobAsync(null, "public.import", new Input("x", "bad"), file: ("a.txt", hello))).Outcome);
        Assert.Equal((1L, 1L, 1L), (await CountAsync(world, "job"), await CountAsync(world, "request_key"), await CountAsync(world, "temporary_file")));
    }

    /// <summary>A visitor must not hold a request open longer than the registration allows, with a file or without.</summary>
    [Fact]
    public async Task A_visitor_has_the_registered_time_also_for_his_file()
    {
        await using var world = await StartAsync();
        var hello = Encoding.UTF8.GetBytes("hello");
        Assert.Equal(202, (await world.StartJobAsync(null, "public.short", new Input("x"), file: ("a.txt", hello))).Status);

        var slow = await world.StartJobAsync(null, "public.short", new Input("x"), file: ("a.txt", hello), change: request => request.Content = new SlowContent(request.Content!));

        Assert.Equal("503 unavailable", slow.Outcome);
        Assert.Equal((1L, 1L), (await CountAsync(world, "job"), await CountAsync(world, "temporary_file")));
    }

    [Fact]
    public async Task With_cut_connections_a_job_starts_once()
    {
        var database = new NpgsqlConnectionStringBuilder(await Schema.CreateDatabaseAsync(postgres)) { Timeout = 5 };
        await using var cut = new CutConnection(database.Port);
        database.Port = cut.Port;
        await using var world = await StartAsync(instances: 2, database: database.ConnectionString, settings: new() { ["Portaqor:Workers:UnfinishedPerContact"] = "100" });
        var jobs = 0;
        foreach (var damage in new Action[] { () => cut.CutAnswers(1), () => cut.CutRequests(1), () => cut.DropClients(1), () => cut.CutAnswers(3) })
        {
            for (var i = 0; i < 4; i++)
            {
                damage();
                var key = NewKey();
                PageAnswer answer;
                var attempt = 0;
                do
                {
                    if (attempt > 0) await Task.Delay(100, Token);
                    answer = await world.StartJobAsync(Ada, "report", new Input($"{jobs}"), key, on: attempt % 2 == 0 ? world.First : world.Second);
                }
                while (answer.Outcome == "503 unavailable" && answer.RetryAfter is not null && ++attempt < 20);

                Assert.Equal(202, answer.Status);
                Assert.Equal(++jobs, await CountAsync(world, "job"));
                cut.CutAnswers(0);
                cut.CutRequests(0);
                cut.DropClients(0);
            }
        }

        Assert.Equal(jobs, await CountAsync(world, "audit_entry"));
    }
}
