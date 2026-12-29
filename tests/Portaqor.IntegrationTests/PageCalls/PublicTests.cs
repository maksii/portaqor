using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.PageCalls.PageWorld;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>Operations that visitors may call.</summary>
public sealed class PublicTests(PostgresFixture postgres)
{
    private static readonly PublicLimits Wide = new(BodyKb: 4, Seconds: 10, PerAddressPerMinute: 10_000, PerReferencePerHour: 10_000);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public sealed record Lookup(string Number, string Postcode, string? Captcha = null);

    public sealed record Found(string State, int Run);

    /// <summary>Knows two cases. <c>CAS-9</c> has no postcode, which breaks a careless rule exactly for the row that exists.</summary>
    public sealed class PostcodeRule(Counts counts) : IAccessEvaluator
    {
        public async Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref counts.Rules);
            Assert.Equal(question.Originator.Kind is OriginatorKind.Visitor, question.ClientAddress is not null);
            var input = (Lookup)question.Input!;
            if (counts.RuleDelay is { } delay && input.Number == "CAS-1") await Task.Delay(delay, cancellationToken);
            if (counts.IsDataverseDown) throw new PortaqorException(ErrorCode.Unavailable, "Dataverse does not answer.");
            return input switch
            {
                { Number: "CAS-1", Postcode: "1011AB" } => AccessAnswer.Allow(),
                { Number: "CAS-9" } => throw new InvalidOperationException("The row has no postcode."),
                { Number: "CAS-1" } => AccessAnswer.Deny("Wrong postcode."),
                _ => AccessAnswer.Deny("No such case."),
            };
        }
    }

    /// <summary>Asks a provider by POST, and each code of it counts once.</summary>
    public sealed class Captcha(Counts counts) : IBotCheck
    {
        public Task<bool> PassesAsync(string answer, AccessQuestion question, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref counts.BotChecks);
            // Code that never awaits, and code that is wrong.
            if (answer == "blocks") Thread.Sleep(2000);
            return answer == "nothing" ? null! : AskAsync(answer, question, cancellationToken);
        }

        private static async Task<bool> AskAsync(string answer, AccessQuestion question, CancellationToken cancellationToken)
        {
            if (answer == "breaks") throw new InvalidOperationException("The provider is down.");
            if (answer == "hangs") await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (answer == "late") throw new TimeoutException();
            if (answer == "away") throw new PortaqorException(ErrorCode.Unavailable, "The provider is down.") { RetryAfter = TimeSpan.FromSeconds(3) };
            if (answer == "busy") throw new PortaqorException(ErrorCode.Limited, "The provider is busy.");
            using var client = question.Service("captcha");
            using var response = await client.PostAsJsonAsync("verify", new { answer }, cancellationToken);
            return (await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken))!["success"]!.GetValue<bool>();
        }
    }

    public sealed class Counts
    {
        internal int Rules;
        internal int BotChecks;
        internal int Runs;

        public TimeSpan? RuleDelay { get; set; }

        public bool IsDataverseDown { get; set; }

        public TaskCompletionSource? Hold { get; set; }
    }

    public sealed class Once(Counts counts) : IBotCheck
    {
        public Task<bool> PassesAsync(string answer, AccessQuestion question, CancellationToken cancellationToken) =>
            Task.FromResult(Interlocked.Increment(ref counts.BotChecks) == 1);
    }

    private readonly Counts _counts = new();

    private async Task<(PageWorld World, FakeService Provider)> StartAsync(
        PublicLimits? limits = null, int instances = 1, string? database = null, Dictionary<string, string?>? settings = null)
    {
        var used = new HashSet<string>();
        var provider = await FakeService.StartAsync();
        provider.On("POST", "/verify", request =>
        {
            var answer = JsonNode.Parse(request.Text)!["answer"]!.GetValue<string>();
            lock (used) return new JsonObject { ["success"] = answer.StartsWith("good", StringComparison.Ordinal) && used.Add(answer) };
        });
        settings = new(settings ?? [])
        {
            ["Portaqor:Services:captcha:Url"] = provider.Url.AbsoluteUri, ["Portaqor:Services:captcha:AllowedNetworks:0"] = "127.0.0.0/8",
        };
        settings.TryAdd("Portaqor:Limits:FailedPublicCall", "00:00:00.200");
        settings.TryAdd("Portaqor:Limits:PublicPerAddressPerMinute", "10000");
        // The addresses of the visitors come through a proxy.
        settings["Portaqor:Proxy:None"] = null;
        settings["Portaqor:Proxy:KnownNetworks:0"] = "127.0.0.0/8";
        var world = await PageWorld.StartAsync(postgres, Register, settings, instances: instances, database: database, services: services =>
            services.AddSingleton(_counts));
        return (world, provider);

        void Register(PortaqorBuilder p)
        {
            p.Service("captcha", ServiceSignIn.None());
            p.Operation<Lookup, Found>("status").WithoutRecord("test").Allow(Rule.Custom<PostcodeRule>()).Public(limits ?? Wide, input => input.Number).ReadOnly().Handle(RunAsync);
            p.Operation<Lookup, Found>("status.checked").WithoutRecord("test").Allow(Rule.Custom<PostcodeRule>()).Public(limits ?? Wide, input => input.Number)
                .BotCheck<Captcha>(input => input.Captcha).ReadOnly().Handle(RunAsync);
            p.Operation<Lookup, Found>("request").WithoutRecord("test").Allow(Rule.Custom<PostcodeRule>()).Public(limits ?? Wide, input => input.Number)
                .BotCheck<Captcha>(input => input.Captcha).Handle(RunAsync);
            p.Operation<Lookup, Found>("private").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(RunAsync);
        }

        async Task<Found> RunAsync(OperationContext context, Lookup input, CancellationToken cancellationToken)
        {
            var run = Interlocked.Increment(ref _counts.Runs);
            if (_counts.Hold is { } hold) await hold.Task;
            return new Found($"{context.Originator.Kind}", run);
        }
    }

    private static Action<HttpRequestMessage> From(string address) => request => request.Headers.Add("X-Forwarded-For", address);

    [Fact]
    public async Task A_visitor_gets_what_the_rule_and_the_bot_check_allow()
    {
        var (world, provider) = await StartAsync();
        await using var _ = world;
        await using var __ = provider;

        // Both with a request to the provider by POST, although the operation is read-only: a question is no change.
        Assert.Equal("200", (await world.RunAsync(null, "status.checked", new Lookup("CAS-1", "1011AB", "good-1"))).Outcome);
        var answer = await world.RunAsync(null, "request", new Lookup("CAS-1", "1011AB", "good-2"));
        Assert.Equal(("200", "Visitor"), (answer.Outcome, answer.Json.GetProperty("state").GetString()));
        // With a token the originator is the contact, and the rest stays.
        Assert.Equal("Contact", (await world.RunAsync(Ada, "status", new Lookup("CAS-1", "1011AB"))).Json.GetProperty("state").GetString());
        // An invalid token does not become a visitor.
        Assert.Equal("401 sign_in", (await world.RunAsync(null, "status", new Lookup("CAS-1", "1011AB"), change: request => request.Headers.Add("Authorization", "Bearer nonsense"))).Outcome);
        Assert.Equal("401 sign_in", (await world.RunAsync(null, "private", new Lookup("CAS-1", "1011AB"))).Outcome);
        var runs = _counts.Runs;

        foreach (var (operation, input) in new[]
        {
            ("status", new Lookup("CAS-1", "9999XX")), ("status", new Lookup("CAS-2", "1011AB")), ("status", new Lookup("CAS-9", "1011AB")),
            ("status.checked", new Lookup("CAS-1", "1011AB", "bad")), ("status.checked", new Lookup("CAS-1", "1011AB", "good-1")), ("status.checked", new Lookup("CAS-1", "1011AB", "")),
            ("request", new Lookup("CAS-1", "1011AB")), ("request", new Lookup("CAS-1", "1011AB", "breaks")),
        }) Assert.Equal("403 denied", (await world.RunAsync(null, operation, input)).Outcome);

        // Only an outage of Dataverse says that it is one.
        _counts.IsDataverseDown = true;
        var away = await world.RunAsync(null, "status", new Lookup("CAS-1", "1011AB"));
        Assert.Equal("503 unavailable", away.Outcome);
        Assert.NotNull(away.RetryAfter);
        Assert.Equal("400 invalid", (await world.RunAsync(null, "status", new Lookup(" \u200B", "1011AB"))).Outcome);
        Assert.Equal("413 too_large", (await world.RunAsync(null, "status", new Lookup("CAS-1", new string('x', 4096)))).Outcome);
        Assert.Equal(runs, _counts.Runs);
    }

    [Fact]
    public async Task A_bot_check_without_an_answer_lets_nobody_in_and_is_no_refusal()
    {
        var (world, provider) = await StartAsync(settings: new() { ["Portaqor:Limits:Evaluator"] = "00:00:00.300" });
        await using var _ = world;
        await using var __ = provider;
        var key = NewKey();

        foreach (var answer in new[] { "hangs", "blocks", "late", "away", "busy" })
        {
            var refused = await world.RunAsync(null, "request", new Lookup("CAS-1", "1011AB", answer), key);
            Assert.Equal((answer, "503 unavailable"), (answer, refused.Outcome));
            // With it the client would send the same code again, and one that works once can be used up.
            Assert.Null(refused.RetryAfter);
        }

        Assert.Equal("403 denied", (await world.RunAsync(null, "request", new Lookup("CAS-1", "1011AB", "nothing"), key)).Outcome);
        Assert.Equal((0, 0), (_counts.Rules, _counts.Runs));
        // Nothing has happened, so a new code passes with the same key.
        Assert.Equal("200", (await world.RunAsync(null, "request", new Lookup("CAS-1", "1011AB", "good-later"), key)).Outcome);
    }

    [Fact]
    public async Task A_repeated_call_gets_its_answer_without_another_check()
    {
        var (world, provider) = await StartAsync();
        await using var _ = world;
        await using var __ = provider;
        var input = new Lookup("CAS-1", "1011AB", "good-once");
        var key = NewKey();

        var first = await world.RunAsync(null, "request", input, key);
        var second = await world.RunAsync(null, "request", input, key);

        // The code of the provider is used up, so another check would refuse the visitor who lost his connection.
        Assert.Equal(("200", "200"), (first.Outcome, second.Outcome));
        Assert.Equal(1, second.Json.GetProperty("run").GetInt32());
        Assert.Equal((1, 1, 1), (_counts.Rules, _counts.BotChecks, _counts.Runs));
        Assert.Equal("422 key_reused", (await world.RunAsync(null, "request", input with { Postcode = "9999XX" }, key)).Outcome);
        // Each of them counted for the address, and only new work for the record.
        Assert.Equal(3L, await world.QueryAsync<long>("SELECT sum(hits) FROM portaqor.counter WHERE expires_at - window_start <= interval '3 minutes'"));
        Assert.Equal(2L, await world.QueryAsync<long>("SELECT sum(hits) FROM portaqor.counter WHERE expires_at - window_start > interval '3 minutes'"));
        // Another visitor with another key, and a contact with the same one, get nothing of it.
        Assert.Equal("403 denied", (await world.RunAsync(null, "request", input)).Outcome);
        Assert.Equal("403 denied", (await world.RunAsync(Ada, "request", input, key)).Outcome);
    }

    [Theory]
    [InlineData("operations/request", 200)]
    [InlineData("jobs/report", 202)]
    public async Task A_signed_in_repeat_needs_an_active_contact_but_no_second_code(string path, int status)
    {
        await using var product = await Product.StartAsync(postgres, p =>
        {
            p.Operation<Lookup, Found>("request").WithoutRecord("test").Allow(Rule.Custom<PostcodeRule>()).Public(Wide, input => input.Number)
                .BotCheck<Once>(input => input.Captcha).Handle((_, _, _) => Task.FromResult(new Found("Private", Interlocked.Increment(ref _counts.Runs))));
            p.Job<Lookup, None>("report").WithoutRecord("test").Allow(Rule.Custom<PostcodeRule>()).StartableByPages().Public(Wide, input => input.Number)
                .BotCheck<Once>(input => input.Captcha).Handle((_, _, _) => Task.FromResult(None.Value));
        }, new ProductOptions
        {
            Prepare = new CaseWorld().Prepare,
            Services = services => services.AddSingleton(_counts),
            Settings = new Dictionary<string, string?> { ["Portaqor:Workers:Roles:0"] = "Api", ["Portaqor:Decisions:MaxAge"] = "00:00:00" },
        });
        var portal = product.Site.Portal;
        var request = new PageCall(product.Url, product.Site.Name, portal.Url, portal.Token(CaseWorld.Ada), path, new Lookup("CAS-1", "1011AB", "once")) { Key = NewKey() };
        var first = await request.SendAsync();
        Assert.Equal(status, first.Status);
        await AssertRepeatedAsync();

        product.Dataverse.Update("contact", CaseWorld.Ada, new { statecode = 1 });
        Assert.Equal("403 denied", (await request.SendAsync()).Outcome);
        product.Dataverse.Update("contact", CaseWorld.Ada, new { statecode = 0 });
        await AssertRepeatedAsync();
        Assert.Equal((1, 1, status == 200 ? 1 : 0), (_counts.Rules, _counts.BotChecks, _counts.Runs));

        async Task AssertRepeatedAsync()
        {
            var repeated = await request.SendAsync();
            Assert.Equal(status, repeated.Status);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(first.Text), JsonNode.Parse(repeated.Text)));
        }
    }

    [Fact]
    public async Task A_refused_bot_check_frees_the_key()
    {
        var (world, provider) = await StartAsync();
        await using var _ = world;
        await using var __ = provider;
        var key = NewKey();

        Assert.Equal("403 denied", (await world.RunAsync(null, "request", new Lookup("CAS-1", "1011AB", "bad"), key)).Outcome);
        Assert.Equal(0L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.request_key"));
        Assert.Equal("200", (await world.RunAsync(null, "request", new Lookup("CAS-1", "1011AB", "good-new"), key)).Outcome);
        // So does a refusing rule.
        var other = NewKey();
        Assert.Equal("403 denied", (await world.RunAsync(null, "request", new Lookup("CAS-1", "9999XX", "good-3"), other)).Outcome);
        Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.request_key"));
    }

    [Fact]
    public async Task A_visitor_needs_a_key_of_256_random_bits()
    {
        var (world, provider) = await StartAsync();
        await using var _ = world;
        await using var __ = provider;
        foreach (var weak in new[] { "0123456789abcdef", new string('A', 43), "abcabcabcabcabcabcabcabcabcabcabcabcabcabca" })
        {
            var answer = await world.RunAsync(null, "request", new Lookup("CAS-1", "1011AB", "good"), weak);
            Assert.True(answer.Outcome == "400 invalid", $"{weak}: {answer.Outcome}");
            Assert.True(answer.Json.GetProperty("errors").TryGetProperty("Idempotency-Key", out var _));
        }
    }

    [Fact]
    public async Task Guesses_are_limited_for_each_record_and_address_on_all_instances_together()
    {
        var (world, provider) = await StartAsync(new PublicLimits(4, 10, 10_000, PerReferencePerHour: 10), instances: 2);
        await using var _ = world;
        await using var __ = provider;
        await LimitWindow.HasLeftAsync(world.First, TimeSpan.FromSeconds(20));
        string[] spellings = ["CAS-1", "cas-1", " CAS-1 ", "ＣＡＳ-1"];

        var answers = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => world.RunAsync(
            null, "status", new Lookup(spellings[i % 4], $"{i:0000}XX"), change: From("203.0.113.5"), on: i % 2 == 0 ? world.First : world.Second)));

        Assert.Equal((10, 190), (answers.Count(answer => answer.Outcome == "403 denied"), answers.Count(answer => answer.Outcome == "429 limited")));
        Assert.Equal(10, _counts.Rules);
        Assert.All(answers.Where(answer => answer.Status == 429), answer => Assert.InRange(answer.RetryAfter!.Value, 1, 7200));
        // The limit also hides a right guess.
        Assert.Equal("429 limited", (await world.RunAsync(null, "status", new Lookup("CAS-1", "1011AB"), change: From("203.0.113.5"))).Outcome);
        // Another record, and the real visitor at another address.
        Assert.Equal("403 denied", (await world.RunAsync(null, "status", new Lookup("CAS-2", "1011AB"), change: From("203.0.113.5"))).Outcome);
        Assert.Equal("200", (await world.RunAsync(null, "status", new Lookup("CAS-1", "1011AB"), change: From("198.51.100.1"))).Outcome);
        // One connection with IPv6 has a whole network of addresses.
        var many = await Task.WhenAll(Enumerable.Range(1, 30).Select(i => world.RunAsync(null, "status", new Lookup("CAS-1", "0000XX"), change: From($"2001:db8::{i:x}"))));
        Assert.Equal(10, many.Count(answer => answer.Status == 403));
    }

    [Fact]
    public async Task Calls_are_limited_for_each_address_on_all_instances_together()
    {
        var (world, provider) = await StartAsync(new PublicLimits(4, 10, PerAddressPerMinute: 10, 10_000), instances: 2);
        await using var _ = world;
        await using var __ = provider;
        await LimitWindow.HasLeftAsync(world.First, TimeSpan.FromSeconds(20));

        // Scanning many records from one address.
        var answers = await Task.WhenAll(Enumerable.Range(0, 100).Select(i => world.RunAsync(
            null, "status", new Lookup($"CAS-{i + 100}", "1011AB"), change: From("203.0.113.5"), on: i % 2 == 0 ? world.First : world.Second)));

        Assert.Equal((10, 90), (answers.Count(answer => answer.Status == 403), answers.Count(answer => answer.Outcome == "429 limited")));
        Assert.Equal(10, _counts.Rules);
        Assert.Equal("200", (await world.RunAsync(null, "status", new Lookup("CAS-1", "1011AB"), change: From("198.51.100.1"))).Outcome);
        // Counted for each operation.
        Assert.Equal("403 denied", (await world.RunAsync(null, "status.checked", new Lookup("CAS-1", "1011AB", "bad"), change: From("203.0.113.5"))).Outcome);
        // Before anybody knows who asks, a refusal is only counted.
        Assert.Equal(90, world.Journal.Refusals.Count(refusal => refusal.Reason is Portaqor.Scry.RefusalReason.Limit));
    }

    [Fact]
    public async Task Visitors_have_a_smaller_share_and_never_the_places_of_contacts()
    {
        // One percent of 500 places.
        var (world, provider) = await StartAsync(settings: new() { ["Portaqor:Limits:PublicCapacityPercent"] = "1", ["Portaqor:Limits:PublicPerAddressPerMinute"] = "20" });
        await using var _ = world;
        await using var __ = provider;
        _counts.Hold = new TaskCompletionSource();
        var waiting = Enumerable.Range(0, 5).Select(_ => world.RunAsync(null, "status", new Lookup("CAS-1", "1011AB"))).ToList();
        await Eventually.TrueAsync(() => _counts.Runs == 5);

        var refused = await world.RunAsync(null, "status", new Lookup("CAS-1", "1011AB"));
        var contacts = Enumerable.Range(0, 20).Select(_ => world.RunAsync(Guid.NewGuid(), "private", new Lookup("CAS-1", "1011AB"))).ToList();
        await Eventually.TrueAsync(() => _counts.Runs == 25);
        _counts.Hold.SetResult();

        Assert.Equal(("429 limited", 1), (refused.Outcome, refused.RetryAfter));
        Assert.All(await Task.WhenAll([.. waiting, .. contacts]), answer => Assert.Equal("200", answer.Outcome));
        // The places are free again, until this instance has seen the address 20 times in a minute.
        _counts.Hold = null;
        var outcomes = new List<string>();
        for (var i = 0; i < 20; i++) outcomes.Add((await world.RunAsync(null, "status", new Lookup("CAS-1", "1011AB"))).Outcome);
        Assert.Equal([.. Enumerable.Repeat("200", 14), .. Enumerable.Repeat("429 limited", 6)], outcomes);
    }

    [Fact]
    public async Task Nobody_can_tell_why_a_call_was_refused()
    {
        // The usual time. A shorter one is over too often before the rule has answered when the machine is busy.
        var (world, provider) = await StartAsync(settings: new() { ["Portaqor:Limits:FailedPublicCall"] = "00:00:00.500" });
        await using var _ = world;
        await using var __ = provider;
        // The row that exists costs time, as a request to Dataverse does.
        _counts.RuleDelay = TimeSpan.FromMilliseconds(60);
        (string Name, Lookup Input)[] kinds = [("wrong postcode", new("CAS-1", "9999XX")), ("no such case", new("CAS-2", "1011AB")), ("rule breaks", new("CAS-9", "1011AB"))];
        await world.RunAsync(null, "status", kinds[0].Input);

        // A busy machine makes a difference now and then. A difference that tells something is there every time.
        var differences = new List<string>();
        while (await MeasureAsync() is { } difference)
        {
            differences.Add(difference);
            Assert.True(differences.Count < 4, string.Join('\n', differences));
        }

        // 200 samples each. The rule alone would make a difference of 60 ms.
        async Task<string?> MeasureAsync()
        {
            var times = kinds.ToDictionary(kind => kind.Name, _ => new List<double>());
            var bodies = new HashSet<string>();
            for (var round = 0; round < 10; round++)
            {
                await Task.WhenAll(kinds.SelectMany(kind => Enumerable.Repeat(kind, 20)).Select(async kind =>
                {
                    var watch = Stopwatch.StartNew();
                    var answer = await world.RunAsync(null, "status", kind.Input);
                    Assert.Equal("403 denied", answer.Outcome);
                    lock (times)
                    {
                        times[kind.Name].Add(watch.Elapsed.TotalMilliseconds);
                        bodies.Add($"{answer.Status} {string.Join(',', answer.Headers.Concat(answer.ContentHeaders).Where(header => header.Key != "Date").Select(header => $"{header.Key}={string.Join(',', header.Value)}").Order())} {answer.Text.Replace(answer.Reference, "", StringComparison.Ordinal)}");
                    }
                }));
            }

            Assert.Single(bodies);
            Assert.All(times.Values, list => Assert.Equal(200, list.Count));
            Assert.All(times.Values, list => Assert.InRange(list.Min(), 490, double.MaxValue));
            var medians = times.ToDictionary(pair => pair.Key, pair => pair.Value.Order().ElementAt(pair.Value.Count / 2));
            return medians.Values.Max() - medians.Values.Min() < 20 ? null : string.Join(", ", medians);
        }
    }

    [Fact]
    public async Task Without_postgresql_no_visitor_is_served_because_nobody_can_count()
    {
        var database = new NpgsqlConnectionStringBuilder(await Schema.CreateDatabaseAsync(postgres)) { Timeout = 2 };
        await using var cut = new CutConnection(database.Port);
        database.Port = cut.Port;
        var (world, provider) = await StartAsync(database: database.ConnectionString);
        await using var _ = world;
        await using var __ = provider;
        Assert.Equal("200", (await world.RunAsync(null, "status", new Lookup("CAS-1", "1011AB"))).Outcome);
        cut.IsDown = true;

        for (var i = 0; i < 5; i++)
        {
            var refused = await world.RunAsync(null, "status", new Lookup("CAS-1", "1011AB"));
            Assert.Equal("503 unavailable", refused.Outcome);
            Assert.NotNull(refused.RetryAfter);
        }

        Assert.Equal(1, _counts.Runs);
        cut.IsDown = false;
        await Eventually.TrueAsync(async () => (await world.RunAsync(null, "status", new Lookup("CAS-1", "1011AB"))).Status == 200, TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Calls_without_a_token_fill_no_table()
    {
        var (world, provider) = await StartAsync();
        await using var _ = world;
        await using var __ = provider;
        const string Rows = "SELECT coalesce(string_agg(relname || ' ' || n_tup_ins, ', ' ORDER BY relname) FILTER (WHERE n_tup_ins >= 10), 'none') FROM pg_stat_user_tables";

        // One client, so that the connections are used again.
        using var client = world.Client(null);
        await Parallel.ForAsync(0, 10_000, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = Token }, async (_, cancellationToken) =>
        {
            using var response = await client.PostAsJsonAsync("/v1/customers/operations/private", new Lookup("CAS-1", "1011AB"), cancellationToken);
            Assert.Equal(401, (int)response.StatusCode);
        });

        Assert.Equal(10_000, world.Journal.Refusals.Count);
        // The product writes a few rows about itself, such as the one of the instance. A row for each call would be thousands.
        await world.QueryAsync<string>("SELECT pg_stat_force_next_flush()::text");
        await Task.Delay(1500, Token);
        Assert.Equal("none", await world.QueryAsync<string>(Rows));
    }
}
