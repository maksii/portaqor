using Microsoft.Extensions.DependencyInjection;
using Portaqor.Storage;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.PageCalls.PageWorld;

namespace Portaqor.IntegrationTests.PageCalls;

public sealed class PrivacyOptionsTests(PostgresFixture postgres)
{
    private static readonly string[] Variants = ["normal", "strict", "silent"];

    [Fact]
    public async Task Expiring_or_discarding_an_answer_preserves_the_claim_and_original_content_check()
    {
        var calls = 0;
        await using var world = await PageWorld.StartAsync(postgres, p =>
        {
            p.DiscardResults();
            p.Operation<Question, Saved>("submit").WithoutRecord("No record.").Allow(Rule.SignedIn())
                .KeepResultFor(TimeSpan.FromMinutes(3))
                .Handle((context, input, _) =>
                {
                    if (input.Text == "private") context.DiscardResult();
                    return Task.FromResult(new Saved(input.Text, Interlocked.Increment(ref calls)));
                });
        }, instances: 2);
        var (key, other) = (NewKey(), NewKey());
        var normal = new Question("normal");
        var hidden = new Question("private");
        Assert.Equal("200", (await world.RunAsync(Ada, "submit", normal, key)).Outcome);
        Assert.Equal("normal", (await world.RunAsync(Ada, "submit", normal, key, on: world.Second)).Json.GetProperty("text").GetString());
        Assert.Equal("private", (await world.RunAsync(Ada, "submit", hidden, other)).Json.GetProperty("text").GetString());
        Assert.Equal("200 already_done", (await world.RunAsync(Ada, "submit", hidden, other, on: world.Second)).Outcome);
        Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.request_key WHERE result IS NOT NULL AND result::text LIKE '%normal%' AND result_until = created_at + interval '3 minutes'"));
        Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.request_key WHERE result IS NULL AND result_until IS NULL"));
        await world.QueryAsync<Guid>("UPDATE portaqor.request_key SET result_until = now() - interval '1 minute' WHERE result IS NOT NULL RETURNING owner");
        Assert.Equal("200 already_done", (await world.RunAsync(Ada, "submit", normal, key, on: world.Second)).Outcome);
        Assert.Equal("422 key_reused", (await world.RunAsync(Ada, "submit", hidden, key)).Outcome);
        var sweep = world.First.Services.GetServices<IRetentionTask>().Single(task => task.Name == "request_key");
        Assert.False(await sweep.RunBatchAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.request_key WHERE result IS NULL AND result_until IS NULL AND state = 'done'"));
        Assert.Equal("200 already_done", (await world.RunAsync(Ada, "submit", normal, key)).Outcome);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_registration_can_tighten_the_host_limit_or_disable_notes_without_skipping_the_audit()
    {
        await using var world = await PageWorld.StartAsync(postgres, p =>
        {
            p.LimitAuditNotes(2, 20);
            foreach (var name in Variants)
            {
                var operation = p.Operation<Question, None>(name).WithoutRecord("No record.").Allow(Rule.SignedIn());
                if (name == "strict") operation.LimitAuditNotes(1, 12);
                if (name == "silent") operation.LimitAuditNotes(0);
                operation.Handle((context, input, _) =>
                {
                    context.AddAuditNote(input.Text);
                    context.AddAuditNote("second");
                    context.AddAuditNote("third");
                    return Task.FromResult(None.Value);
                });
            }
        });
        foreach (var name in Variants)
            Assert.Equal("200", (await world.RunAsync(Ada, name, new Question("12345😀abcdefghijklmno"), NewKey())).Outcome);
        Assert.Equal(3L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.audit_entry WHERE operation IN ('operation normal', 'operation strict', 'operation silent')"));
        Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.audit_entry WHERE operation = 'operation silent' AND detail IS NULL"));
        var strict = await world.QueryAsync<string>("SELECT detail::text FROM portaqor.audit_entry WHERE operation = 'operation strict'");
        Assert.Contains("12345 [cut]", strict, StringComparison.Ordinal);
        Assert.Contains("left out: 2 more", strict, StringComparison.Ordinal);
        Assert.DoesNotContain("second", strict, StringComparison.Ordinal);
        var normal = await world.QueryAsync<string>("SELECT detail::text FROM portaqor.audit_entry WHERE operation = 'operation normal'");
        Assert.Contains("second", normal, StringComparison.Ordinal);
        Assert.Contains("left out: 1 more", normal, StringComparison.Ordinal);
    }
}
