using Portaqor.IntegrationTests.Storage;
using Portaqor.IntegrationTests.Traverse;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>Shared state whose connection to PostgreSQL breaks after the server has stored it and before the answer arrives.</summary>
public sealed class LostStateTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Without_an_answer_an_addition_counts_once_and_an_update_is_not_repeated()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.Scope("topic").WithoutRecord("test").Allow(Rule.SignedIn());
            p.State<Presence>("list", "topic", TimeSpan.FromMinutes(1));
        });
        await using var cut = new CutConnection((await postgres.ServerAsync()).Port);
        var instance = await lab.StartAsync(new JobInstanceOptions { Port = cut.Port });
        var state = instance.Call(Guid.NewGuid()).State;

        cut.CutAnswerTo(request => request.Contains("INSERT INTO portaqor.shared_state", StringComparison.Ordinal));
        await state.AppendAsync("list", "one", new Presence("added"), 5, Token);
        Assert.True(cut.HasCutAnswer);
        Assert.Equal("added", Assert.Single(await state.GetAsync<Presence>("list", "one", Token)).Value.Status);
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.event WHERE kind = 'state'"));

        // Whether it counted is not known, and sent again it could count twice. So the handler gets the uncertainty.
        await state.UpdateAsync<Presence>("list", "two", "count", _ => new("1"), Token);
        cut.CutAnswerTo(request => request.Contains("UPDATE portaqor.shared_state", StringComparison.Ordinal));
        await Assert.ThrowsAsync<CommitUnknownException>(() => state.UpdateAsync<Presence>("list", "two", "count", old => new(old!.Status + "1"), Token));
        Assert.True(cut.HasCutAnswer);
        Assert.Equal("11", Assert.Single(await state.GetAsync<Presence>("list", "two", Token)).Value.Status);
    }
}
