using CrashHost;
using Npgsql;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.PageCalls.CaseWorld;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>How long a request key counts. Alone, because it waits for the product to delete old keys.</summary>
public sealed class KeyAgeTests(PostgresFixture postgres)
{
    private readonly CaseWorld _cases = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_key_is_new_again_after_a_day()
    {
        await using var product = await _cases.StartAsync(postgres);
        var key = PageWorld.NewKey();
        var input = new Note(Case, "done");
        await RunAsync(product.Site, product.Url, input, key);
        await using var source = NpgsqlDataSource.Create(product.Database);

        // The product deletes old keys every ten seconds.
        foreach (var (age, writes) in new[] { ("23 hours 59 minutes", 1), ("24 hours", 2) })
        {
            await using (var command = source.CreateCommand($"UPDATE portaqor.request_key SET created_at = now() - interval '{age}'")) await command.ExecuteNonQueryAsync(Token);
            await using var count = source.CreateCommand("SELECT count(*) FROM portaqor.request_key");
            if (writes == 1) await Task.Delay(TimeSpan.FromSeconds(12), Token);
            else await Eventually.TrueAsync(async () => await count.ExecuteScalarAsync(Token) is 0L, TimeSpan.FromSeconds(25));

            Assert.Equal("200", (await RunAsync(product.Site, product.Url, input, key)).Outcome);
            Assert.Equal(writes, WritesOf(product.Dataverse));
        }
    }
}
