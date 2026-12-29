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
        p.Job<Input, None>("order.export").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Watch(Rule.SignedIn()).OneAtATime(input => input.Text).Handle(RunAsync);
        p.Operation<Input, Guid>("relay").WithoutRecord("test").Allow(Rule.SignedIn()).AcceptsFile(1, ".txt")
            .Handle((context, input, token) => context.Jobs.StartAsync("strict.import", input, context.File, token));
        p.Job<Input, None>("strict.import").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().AcceptsFile(1, ".txt")
            .Watch(Rule.SignedIn()).OneAtATime(input => input.Text, WhenRunning.RefuseDifferentInput).Handle(RunAsync);
        p.Job<Input, None>("strict.export").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages()
            .Watch(Rule.SignedIn()).OneAtATime(input => input.Text, WhenRunning.RefuseDifferentInput).Handle(RunAsync);
        p.Job<Input, None>("once").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages()
            .Watch(Rule.SignedIn()).OneAtATime(input => input.Text, WhenRunning.Refuse).Handle(RunAsync);
        p.Job<Input, None>("order.import").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().AcceptsFile(1, ".txt").OneAtATime(input => input.Text).Handle(RunAsync);
        p.Job<Input, None>("public.single").WithoutRecord("test").Allow(Rule.Custom<AllowAll>()).StartableByPages()
            .Public(new PublicLimits(4, 10, 1000, 1000), input => input.Text).OneAtATime(input => input.Text).Handle(RunAsync);
        p.Job<Input, None>("server.only").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(RunAsync);

        static Task<None> RunAsync(JobContext context, Input input, CancellationToken cancellationToken) => Task.FromResult(None.Value);
    }

    private Task<PageWorld> StartAsync(int instances = 1, string? database = null, Dictionary<string, string?>? settings = null) => PageWorld.StartAsync(
        postgres, Register, new(NoWorker.Concat(settings ?? [])), instances: instances, database: database,
        services: services => Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, new Counter { Count = () => Interlocked.Increment(ref _botChecks) }));

    private static Task<long> CountAsync(PageWorld world, string table) => world.QueryAsync<long>($"SELECT count(*) FROM portaqor.{table}");

    [Theory]
    [InlineData("report")]
    [InlineData("import")]
    public async Task Equal_inputs_under_different_keys_have_distinct_digests(string job)
    {
        await using var world = await StartAsync(instances: 2);
        var key = NewKey();
        (string, byte[])? file = job == "import" ? ("a.txt", "hello"u8.ToArray()) : null;
        var first = await world.StartJobAsync(Ada, job, new Input("yes"), key, file: file);
        Assert.Equal(202, first.Status);
        Assert.Equal(first.Text, (await world.StartJobAsync(Ada, job, new Input("yes"), key, on: world.Second, file: file)).Text);
        Assert.Equal("422 key_reused", (await world.StartJobAsync(Ada, job, new Input("no"), key, file: file)).Outcome);
        Assert.Equal(202, (await world.StartJobAsync(Ada, job, new Input("yes"), NewKey(), file: file)).Status);
        Assert.Equal(2L, await world.QueryAsync<long>("SELECT count(DISTINCT content_hash) FROM portaqor.request_key"));
    }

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
    public async Task Duplicate_uploads_can_require_the_same_input_filename_and_content_across_instances()
    {
        await using var world = await StartAsync(instances: 2);
        var key = NewKey();
        var input = new Input("order", "a");
        var first = await world.StartJobAsync(Ada, "strict.import", input, file: ("a.txt", "hello"u8.ToArray()));
        Assert.Equal(202, first.Status);
        var id = first.Json.GetProperty("id").GetGuid();
        var same = await world.StartJobAsync(Ben, "strict.import", input, key, file: ("a.txt", "hello"u8.ToArray()), on: world.Second);
        Assert.Equal((200, id), (same.Status, same.Json.GetProperty("id").GetGuid()));
        Assert.True(same.Json.GetProperty("existing").GetBoolean());
        foreach (var (selection, name, text) in new[] { ("b", "a.txt", "hello"), ("a", "b.txt", "hello"), ("a", "a.txt", "world"), ("a", "a.txt", "hi") })
        {
            var refused = await world.StartJobAsync(Ben, "strict.import", new Input("order", selection), file: (name, Encoding.UTF8.GetBytes(text)), on: world.Second);
            Assert.Equal("409 conflict", refused.Outcome);
            Assert.DoesNotContain($"{id}", refused.Text, StringComparison.OrdinalIgnoreCase);
        }

        var relayed = await world.RunAsync(Ben, "relay", input, file: ("a.txt", "hello"u8.ToArray()));
        Assert.Equal((200, id), (relayed.Status, relayed.Json.GetGuid()));
        Assert.Equal("409 conflict", (await world.RunAsync(Ben, "relay", input, file: ("a.txt", "world"u8.ToArray()))).Outcome);
        Assert.Equal((1L, 1L), (await CountAsync(world, "job"), await CountAsync(world, "temporary_file")));
        await world.QueryAsync<Guid>("UPDATE portaqor.job SET state = 'failed', finished_at = now() RETURNING id");
        Assert.Equal(202, (await world.StartJobAsync(Ada, "strict.import", input, file: ("b.txt", "world"u8.ToArray()))).Status);
        Assert.Equal(same.Text, (await world.StartJobAsync(Ben, "strict.import", input, key, file: ("a.txt", "hello"u8.ToArray()))).Text);
    }

    [Fact]
    public async Task Duplicate_starts_racing_with_another_selection_conflict_and_request_replay_still_works()
    {
        await using var world = await StartAsync(instances: 2);
        var first = new Input("order", "a");
        var second = new Input("order", "b");
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => world.StartJobAsync(i % 2 == 0 ? Ada : Ben, "strict.export",
            i % 2 == 0 ? first : second, on: i % 4 < 2 ? world.First : world.Second)));
        Assert.Single(answers, answer => answer.Status == 202);
        Assert.Equal(3, answers.Count(answer => answer.Status == 200));
        Assert.Equal(4, answers.Count(answer => answer.Outcome == "409 conflict"));
        Assert.Equal(1L, await CountAsync(world, "job"));

        var key = NewKey();
        var accepted = await world.StartJobAsync(Ada, "once", first, key);
        Assert.Equal(202, accepted.Status);
        Assert.Equal("409 conflict", (await world.StartJobAsync(Ada, "once", first)).Outcome);
        Assert.Equal(accepted.Text, (await world.StartJobAsync(Ada, "once", first, key)).Text);
        Assert.Equal(202, (await world.StartJobAsync(Ada, "once", new Input(""))).Status);
        Assert.Equal(202, (await world.StartJobAsync(Ada, "once", new Input(""))).Status);
    }

    [Fact]
    public async Task Starts_at_the_same_moment_on_two_instances_give_one_job_that_every_page_can_follow()
    {
        await using var world = await StartAsync(instances: 2);
        for (var round = 0; round < 5; round++)
        {
            var input = new Input($"order-{round}");
            var keys = Enumerable.Range(0, 8).Select(_ => NewKey()).ToArray();
            Task<PageAnswer> SendAsync(int number) => world.StartJobAsync(number % 4 < 2 ? Ada : Ben, "order.export", input, keys[number], on: number % 2 == 0 ? world.First : world.Second);

            var answers = await Task.WhenAll(Enumerable.Range(0, keys.Length).Select(SendAsync));

            Assert.Equal((1, 7), (answers.Count(answer => answer.Status == 202), answers.Count(answer => answer.Status == 200)));
            var id = Assert.Single(answers.Select(answer => answer.Json.GetProperty("id").GetGuid()).Distinct());
            Assert.Equal(["id"], answers.Single(answer => answer.Status == 202).Json.EnumerateObject().Select(member => member.Name));
            Assert.All(answers.Where(answer => answer.Status == 200), answer => Assert.True(answer.Json.GetProperty("existing").GetBoolean()));
            Assert.Equal(round + 1L, await CountAsync(world, "job"));
            foreach (var contact in new[] { Ada, Ben })
            {
                using var client = world.Client(contact, on: world.Second);
                Assert.Equal(200, (await PageAnswer.ReadAsync(await client.GetAsync(new Uri($"/v1/customers/jobs/{id}", UriKind.Relative), Token))).Status);
            }

            // A repeated request keeps its answer, also when the job has ended.
            await world.QueryAsync<Guid>("UPDATE portaqor.job SET state = 'succeeded', finished_at = now() WHERE finished_at IS NULL RETURNING id");
            var again = await Task.WhenAll(Enumerable.Range(0, keys.Length).Select(SendAsync));
            Assert.Equal(answers.Select(answer => (answer.Status, answer.Text)), again.Select(answer => (answer.Status, answer.Text)));
        }

        // Only the starts that did something.
        Assert.Equal(5L, await CountAsync(world, "audit_entry"));
        Assert.Equal(202, (await world.StartJobAsync(Ben, "order.export", new Input("order-0"))).Status);
        // Without a key nothing is limited.
        foreach (var _ in new[] { 1, 2 }) Assert.Equal(202, (await world.StartJobAsync(Ada, "order.export", new Input(""))).Status);
        Assert.Equal("400 invalid", (await world.StartJobAsync(Ada, "order.export", new Input(new string('x', 201)))).Outcome);
    }

    [Fact]
    public async Task Somebody_who_may_not_watch_the_running_job_learns_no_id_and_can_send_the_same_again_later()
    {
        await using var world = await StartAsync();
        var hello = Encoding.UTF8.GetBytes("hello");
        var (adaKey, benKey) = (NewKey(), NewKey());
        Task<PageAnswer> SendAsync(Guid contact, string? key = null) => world.StartJobAsync(contact, "order.import", new Input("MARKED-ORDER"), key, file: ("a.txt", hello));
        var first = await SendAsync(Ada, adaKey);
        var id = first.Json.GetProperty("id").GetGuid();

        var refused = await SendAsync(Ben, benKey);
        Assert.Equal("409 conflict", refused.Outcome);
        Assert.DoesNotContain($"{id}", refused.Text, StringComparison.OrdinalIgnoreCase);
        // The own job of Ada, and no second file.
        var second = await SendAsync(Ada);
        Assert.Equal((200, id), (second.Status, second.Json.GetProperty("id").GetGuid()));
        Assert.Equal((1L, 1L, 1L), (await CountAsync(world, "job"), await CountAsync(world, "temporary_file"), await CountAsync(world, "audit_entry")));
        Assert.Equal(first.Text, (await SendAsync(Ada, adaKey)).Text);
        // Neither the logs nor the database have the key.
        Assert.DoesNotContain("MARKED-ORDER", world.Logs, StringComparison.Ordinal);
        Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job j WHERE single_key IS NOT NULL AND (to_jsonb(j) - 'input')::text NOT LIKE '%MARKED-ORDER%'"));

        await world.QueryAsync<Guid>("UPDATE portaqor.job SET state = 'failed', finished_at = now() RETURNING id");
        Assert.Equal(202, (await SendAsync(Ben, benKey)).Status);
        // Whatever runs now, a repeated request gets its first answer.
        Assert.Equal((202, first.Text), ((await SendAsync(Ada, adaKey)).Status, (await SendAsync(Ada, adaKey)).Text));
        Assert.Equal("409 conflict", (await SendAsync(Ada)).Outcome);
    }

    [Fact]
    public async Task A_contact_with_the_largest_number_of_jobs_still_gets_the_one_that_exists_and_recovers_it()
    {
        await using var world = await StartAsync(instances: 2, settings: new() { ["Portaqor:Workers:UnfinishedPerContact"] = "1" });
        var keys = Enumerable.Range(0, 6).Select(_ => NewKey()).ToArray();
        var answers = await Task.WhenAll(keys.Select((key, number) => world.StartJobAsync(Ada, "order.export", new Input("x"), key, on: number % 2 == 0 ? world.First : world.Second)));
        Assert.Equal((1, 5), (answers.Count(answer => answer.Status == 202), answers.Count(answer => answer.Status == 200)));
        Assert.Equal("429 limited", (await world.StartJobAsync(Ada, "order.export", new Input("y"))).Outcome);

        // A page that lost the answer finds the job in either case.
        foreach (var key in keys)
        {
            using var client = world.Client(Ada);
            client.DefaultRequestHeaders.Add("Idempotency-Key", key);
            using var body = new StringContent("{}", Encoding.UTF8, "application/json");
            var found = await PageAnswer.ReadAsync(await client.PostAsync(new Uri("/v1/customers/job-starts/order.export", UriKind.Relative), body, Token));
            Assert.Equal((200, answers[0].Json.GetProperty("id").GetGuid()), (found.Status, found.Json.GetProperty("id").GetGuid()));
        }
    }

    [Fact]
    public async Task A_visitor_never_learns_of_the_job_of_somebody_else()
    {
        await using var world = await StartAsync();
        var key = NewKey();
        var first = await world.StartJobAsync(null, "public.single", new Input("x"), key);
        Assert.Equal(202, first.Status);
        foreach (var contact in new Guid?[] { null, Ada })
        {
            var refused = await world.StartJobAsync(contact, "public.single", new Input("x"));
            Assert.Equal("409 conflict", refused.Outcome);
            Assert.DoesNotContain(first.Json.GetProperty("id").GetString()!, refused.Text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal((202, first.Text), ((await world.StartJobAsync(null, "public.single", new Input("x"), key)).Status, (await world.StartJobAsync(null, "public.single", new Input("x"), key)).Text));
        Assert.Equal((1L, 1L), (await CountAsync(world, "job"), await CountAsync(world, "request_key")));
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

    [Theory]
    [InlineData("report")]
    [InlineData("order.export")]
    public async Task With_cut_connections_a_job_starts_once(string type)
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
                    answer = await world.StartJobAsync(Ada, type, new Input($"{jobs}"), key, on: attempt % 2 == 0 ? world.First : world.Second);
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
