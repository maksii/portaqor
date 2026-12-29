using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.IntegrationTests.Echo;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>A rule of the consumer that gets no answer in time cannot tell. That is another answer than "no".</summary>
public sealed class RuleTimeoutTests(PostgresFixture postgres)
{
    private const int Factor = 20;
    private static readonly Guid Ada = Guid.CreateVersion7();

    private sealed record Found(int Count);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_rule_that_runs_out_of_time_answers_503_and_a_refusal_403()
    {
        var rule = new Evaluator();
        rule.Gives(AccessAnswer.Allow());
        await using var product = await StartAsync(rule, TimeProvider.System, "00:00:01");
        Assert.Equal(200, (await RunAsync(product)).Status);

        // It ignores its token, as code that waits for something else can.
        rule.Answer = async (_, _) => { await Task.Delay(TimeSpan.FromSeconds(3), CancellationToken.None); return AccessAnswer.Allow(); };
        var late = await RunAsync(product);
        Assert.Equal((503, "unavailable"), (late.Status, late.Json.GetProperty("code").GetString()));
        Assert.False(late.Json.TryGetProperty("count", out _));

        rule.Gives(AccessAnswer.Deny("closed"));
        var refused = await RunAsync(product);
        Assert.Equal((403, "denied"), (refused.Status, refused.Json.GetProperty("code").GetString()));
    }

    [Fact]
    public async Task An_open_scope_outlives_a_late_answer_and_ends_with_a_refusal()
    {
        var rule = new Evaluator();
        rule.Gives(AccessAnswer.Allow());
        // At this speed two seconds are the forty of the clock.
        await using var product = await StartAsync(rule, new FastTime(Factor), "00:00:10");
        await EchoWorld.IsReadingAsync(product);
        await using var stream = await PageStream.OpenAsync(product.Client(Ada), "customers", new { scopes = new[] { new { name = "order", key = "7" } } });
        await stream.UntilAsync("ready");

        var late = 0;
        rule.Answer = async (_, _) =>
        {
            Interlocked.Increment(ref late);
            await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None);
            return AccessAnswer.Allow();
        };
        await Eventually.PassesAsync(() => { Assert.True(Volatile.Read(ref late) >= 2); return Task.CompletedTask; });
        Assert.False(stream.HasEnded);
        Assert.DoesNotContain(stream.Events, received => received.Event is "end" or "refused");

        // What happened in the meantime arrives with the next answer that allows.
        var system = EchoWorld.Call(product, new Originator(OriginatorKind.System, Name: "erp"), "customers");
        await system.Live.ChangedAsync("order", "7", Token);
        rule.Gives(AccessAnswer.Allow());
        await stream.UntilAsync("changed");

        rule.Gives(AccessAnswer.Deny("closed"));
        await stream.UntilAsync("end");

        // Whoever asks "why did it disappear?" gets an answer: once that nobody could tell for a while, and once why it ended.
        await using var source = NpgsqlDataSource.Create(product.Database);
        await Eventually.PassesAsync(async () =>
        {
            var found = new List<(string Code, short Status, string Operation, string Reason)>();
            await using var command = source.CreateCommand("SELECT code, status, operation, reason, contact_id, reference FROM portaqor.request_problem ORDER BY status");
            await using var reader = await command.ExecuteReaderAsync(Token);
            while (await reader.ReadAsync(Token))
            {
                Assert.Equal(Ada, reader.GetGuid(4));
                Assert.Matches("^[0-9A-Z]{4}-[0-9A-Z]{4}$", reader.GetString(5));
                found.Add((reader.GetString(0), reader.GetInt16(1), reader.GetString(2), reader.GetString(3)));
            }

            Assert.Contains(found, problem => problem is { Code: "denied", Status: 403 } && problem.Reason.StartsWith("The scope 'order' ended on an open page: ", StringComparison.Ordinal)
                && problem.Reason.Contains("closed", StringComparison.Ordinal));
            Assert.Contains(found, problem => problem is { Code: "unavailable", Status: 503 } && problem.Reason.StartsWith("The scope 'order' is on hold on an open page: ", StringComparison.Ordinal));
            // Twenty times faster, so several minutes can have passed. Each has one at most.
            Assert.InRange(found.Count, 2, 6);
        });
    }

    private Task<Product> StartAsync(Evaluator rule, TimeProvider time, string limit) => Product.StartAsync(
        postgres,
        p =>
        {
            var both = Rule.All(Rule.SignedIn(), Rule.Custom<Evaluator>());
            p.Operation<CaseInput, Found>("order.show").WithoutRecord("Invented for tests.").Allow(both).ReadOnly().Handle((_, _, _) => Task.FromResult(new Found(1)));
            p.Scope("order").WithoutRecord("Invented for tests.").Allow(both);
        },
        new ProductOptions
        {
            Prepare = site => { site.Portal.Time = time; site.Dataverse.Add("contact", Ada, new { fullname = "Ada" }); },
            Services = services => services.AddSingleton(rule).AddSingleton(time),
            Settings = new Dictionary<string, string?> { ["Portaqor:Limits:Evaluator"] = limit, ["Portaqor:Live:SlowReader"] = "00:01:00", ["Portaqor:Live:StreamDuration"] = "00:30:00" },
        });

    private static Task<PageAnswer> RunAsync(Product product) =>
        new PageCall(product.Url, product.Site.Name, product.Site.Portal.Url, product.Site.Portal.Token(Ada), "operations/order.show", new { caseId = Guid.CreateVersion7() })
        {
            Change = request => request.Headers.Remove("Idempotency-Key"),
        }.SendAsync();
}
