using System.Net.Http.Json;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.PageCalls.PageWorld;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>Services that take their question by POST or start work on GET.</summary>
public sealed class QuestionTests(PostgresFixture postgres)
{
    public sealed record Ask(string Path);

    public sealed record Versions(string Text);

    [Fact]
    public async Task A_read_only_operation_asks_by_POST_and_stores_no_answer()
    {
        var (world, catalogue) = await StartAsync();
        await using var _ = world;
        await using var __ = catalogue;

        var asked = await world.RunAsync(Ada, "ask", new Ask("versions"));
        Assert.Equal("200", asked.Outcome);
        Assert.Contains("v7", asked.Text, StringComparison.Ordinal);
        Assert.Equal(0, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.request_key"));

        // Without the mark it is refused as before, and the service hears nothing.
        Assert.Equal("500 failed", (await world.RunAsync(Ada, "ask", new Ask("orders"))).Outcome);
        Assert.Equal("500 failed", (await world.RunAsync(Ada, "ask", new Ask("versions?delete=1"))).Outcome);
        Assert.Single(catalogue.Requests);
        Assert.Equal(2, world.Journal.Calls.Count(call => call.Error?.Message.Contains(
            "registered with ReadOnly, so the call of the service 'catalogue' is not possible", StringComparison.Ordinal) is true));
    }

    [Fact]
    public async Task A_question_before_a_failure_leaves_the_key_of_an_operation_that_writes_free()
    {
        var (world, catalogue) = await StartAsync();
        await using var _ = world;
        await using var __ = catalogue;

        var (question, change) = (NewKey(), NewKey());
        for (var i = 0; i < 2; i++) Assert.Equal("500 failed", (await world.RunAsync(Ada, "break", new Ask("versions"), question)).Outcome);
        Assert.Equal(2, catalogue.Requests.Count);

        Assert.Equal("500 failed", (await world.RunAsync(Ada, "break", new Ask("orders"), change)).Outcome);
        Assert.Equal("409 outcome_unknown", (await world.RunAsync(Ada, "break", new Ask("orders"), change)).Outcome);
        Assert.Equal(3, catalogue.Requests.Count);
    }

    [Theory]
    [InlineData("start-copy?id=1", "500 failed", "409 outcome_unknown", 1)]
    // As before: three attempts, and the key is free again.
    [InlineData("copies?id=1", "500 failed", "500 failed", 6)]
    public async Task A_page_cannot_start_the_work_of_a_GET_twice(string path, string first, string second, int requests)
    {
        var (world, catalogue) = await StartAsync();
        await using var _ = world;
        await using var __ = catalogue;
        catalogue.Script.Always(Reply.Status(500));

        var key = NewKey();
        Assert.Equal(first, (await world.RunAsync(Ada, "copy", new Ask(path), key)).Outcome);
        Assert.Equal(second, (await world.RunAsync(Ada, "copy", new Ask(path), key)).Outcome);

        Assert.Equal(requests, catalogue.Requests.Count);
    }

    private async Task<(PageWorld World, FakeService Catalogue)> StartAsync()
    {
        var catalogue = await FakeService.StartAsync();
        catalogue.On("POST", "/versions", _ => new System.Text.Json.Nodes.JsonObject { ["version"] = "v7" });
        var world = await PageWorld.StartAsync(postgres, p =>
        {
            p.Service("catalogue", ServiceSignIn.None());
            p.Service("catalogue").Asks("versions").Changes("start-copy");
            p.Operation<Ask, None>("copy").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
            {
                using var answer = await context.Service("catalogue").GetAsync(input.Path, cancel);
                answer.EnsureSuccessStatusCode();
                return None.Value;
            });
            p.Operation<Ask, Versions>("ask").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle(AskAsync);
            p.Operation<Ask, Versions>("break").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
            {
                await AskAsync(context, input, cancel);
                throw new InvalidOperationException("Breaks after the question.");
            });
        }, new() { ["Portaqor:Services:catalogue:Url"] = catalogue.Url.AbsoluteUri, ["Portaqor:Services:catalogue:AllowedNetworks:0"] = "127.0.0.0/8" });
        return (world, catalogue);
    }

    private static async Task<Versions> AskAsync(OperationContext context, Ask input, CancellationToken cancellationToken)
    {
        using var answer = await context.Service("catalogue").PostAsJsonAsync(input.Path, Enumerable.Range(1, 2), cancellationToken);
        return new(await answer.Content.ReadAsStringAsync(cancellationToken));
    }
}
