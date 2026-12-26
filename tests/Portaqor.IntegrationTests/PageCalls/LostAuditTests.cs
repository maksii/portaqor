using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.PageCalls.PageWorld;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>Audit entries of page calls when the answer of the commit that stores one is lost: each is there once, together with what it is about.</summary>
public sealed class LostAuditTests(PostgresFixture postgres)
{
    private const string Entries =
        "SELECT coalesce(string_agg(operation || ' ' || coalesce(outcome, '?'), ', ' ORDER BY operation), '') FROM portaqor.audit_entry WHERE operation <> 'job order'";

    /// <summary>The start of the job and its end.</summary>
    private const string OfJob = "SELECT coalesce(string_agg(outcome, ', ' ORDER BY id), '') FROM portaqor.audit_entry WHERE operation = 'job order'";

    private readonly Cases _cases = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<(PageWorld World, CutConnection Cut)> StartAsync()
    {
        var database = new NpgsqlConnectionStringBuilder(await Schema.CreateDatabaseAsync(postgres)) { Timeout = 5 };
        var cut = new CutConnection(database.Port);
        database.Port = cut.Port;
        var world = await PageWorld.StartAsync(postgres, p =>
        {
            _cases.Register(p);
            p.Job<Question, None>("order").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Input<Question>("approval")
                .Handle(async (c, _, cancellationToken) =>
                {
                    await c.WaitForAsync<Question>("approval", TimeSpan.FromHours(1), cancellationToken);
                    return None.Value;
                });
        }, database: database.ConnectionString);
        return (world, cut);
    }

    [Theory]
    [InlineData("cancel", "job.cancel succeeded", "cancelled")]
    [InlineData("input", "job.input succeeded", "succeeded")]
    public async Task A_change_of_a_job_by_a_page_is_entered_once(string route, string entry, string end)
    {
        var (world, cut) = await StartAsync();
        await using var cutting = cut;
        await using var running = world;
        var started = await world.StartJobAsync(Ada, "order", new Question("chairs"));
        var id = started.Json.GetProperty("id").GetGuid();
        var state = $"SELECT state FROM portaqor.job WHERE id = '{id}'";
        await Eventually.PassesAsync(async () => Assert.Equal("waiting", await world.QueryAsync<string>(state)));

        cut.CutAnswerTo(CutConnection.StoresAudit);
        object body = route == "cancel" ? new { } : new { name = "approval", value = new Question("yes") };
        var portal = world.Site().Portal;
        var answer = await new PageCall(world.First.Url, "customers", portal.Url, portal.Token(Ada), $"jobs/{id}/{route}", body) { Key = NewKey() }.SendAsync(null);

        Assert.Equal((202, true), (answer.Status, cut.HasCutAnswer));
        await Eventually.PassesAsync(async () => Assert.Equal(end, await world.QueryAsync<string>(state)));
        await Eventually.PassesAsync(async () => Assert.Equal($"succeeded, {end}", await world.QueryAsync<string>(OfJob)));
        Assert.Equal(entry, await world.QueryAsync<string>(Entries));
    }

    [Fact]
    public async Task The_start_of_a_job_by_a_page_is_entered_once()
    {
        var (world, cut) = await StartAsync();
        await using var cutting = cut;
        await using var running = world;

        cut.CutAnswerTo(CutConnection.StoresAudit);
        var answer = await world.StartJobAsync(Ada, "order", new Question("chairs"));

        Assert.Equal((202, true), (answer.Status, cut.HasCutAnswer));
        Assert.Equal("succeeded", await world.QueryAsync<string>(OfJob));
        Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job"));
    }

    /// <summary>An operation that changes something has a request key. With required audit its entry is stored with the claim of the key.</summary>
    [Theory]
    [InlineData("case.save", false)]
    [InlineData("case.audited", false)]
    [InlineData("case.audited", true)]
    public async Task The_entry_of_a_changing_operation_is_stored_once_with_its_outcome(string operation, bool atOutcome)
    {
        var row = Guid.Parse("0a000000-0000-4000-8000-000000000001");
        var (world, cut) = await StartAsync();
        await using var cutting = cut;
        await using var running = world;
        world.Access.Rows[row] = "v1";
        await Cases.CreateTableAsync(world);
        _cases.Work = (_, input, _) =>
        {
            if (atOutcome || operation == "case.save") cut.CutAnswerTo(CutConnection.StoresAudit);
            return Task.FromResult(input.Text);
        };
        if (!atOutcome && operation == "case.audited") cut.CutAnswerTo(CutConnection.StoresAudit);

        var answer = await world.RunAsync(Ada, operation, new Save(row, "one"));

        Assert.Equal(("200", true), (answer.Outcome, cut.HasCutAnswer));
        Assert.Equal($"operation {operation} succeeded", await world.QueryAsync<string>(Entries));
        Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM public.effect"));
    }

    /// <summary>A read only operation with required audit stores nothing but its entry, before the handler and after it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_entry_of_a_reading_operation_is_stored_once_with_its_outcome(bool atOutcome)
    {
        var (world, cut) = await StartAsync();
        await using var cutting = cut;
        await using var running = world;
        _cases.Ask = (_, _) =>
        {
            if (atOutcome) cut.CutAnswerTo(CutConnection.StoresAudit);
            return Task.FromResult("answer");
        };
        if (!atOutcome) cut.CutAnswerTo(CutConnection.StoresAudit);

        var answer = await world.RunAsync(Ada, "ask.audited", new Question("x"));

        Assert.True(cut.HasCutAnswer);
        Assert.Equal("200", answer.Outcome);
        Assert.Equal("operation ask.audited succeeded", await world.QueryAsync<string>(Entries));
    }

    /// <summary>The entry of a call that fails after it has changed something.</summary>
    [Fact]
    public async Task The_entry_of_a_failure_is_stored_once()
    {
        var (world, cut) = await StartAsync();
        await using var cutting = cut;
        await using var running = world;
        _cases.Ask = (_, _) =>
        {
            cut.CutAnswerTo(CutConnection.StoresAudit);
            throw new InvalidOperationException("No.");
        };

        var answer = await world.RunAsync(Ada, "ask.audited", new Question("x"));

        Assert.True(cut.HasCutAnswer);
        Assert.Equal(500, answer.Status);
        Assert.Equal("operation ask.audited failed", await world.QueryAsync<string>(Entries));
    }
}
