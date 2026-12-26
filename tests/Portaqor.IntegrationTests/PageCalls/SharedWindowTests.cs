using System.Security.Cryptography;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Pipeline;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>The limit that instances share, at the border between two windows.</summary>
public sealed class SharedWindowTests(PostgresFixture postgres)
{
    [Fact]
    public async Task No_second_burst_gets_through_right_after_a_window_ends()
    {
        var connection = await Schema.CreateDatabaseAsync(postgres);
        // A clock of the database that the test sets. PostgreSQL finds the function first because of the search path.
        using var test = new TestDatabase(new NpgsqlConnectionStringBuilder(connection) { SearchPath = "fake,pg_catalog" }.ConnectionString);
        await test.ExecuteAsync("""
            CREATE SCHEMA fake;
            CREATE TABLE fake.clock (value timestamptz NOT NULL);
            INSERT INTO fake.clock VALUES ('2027-05-05T10:00:59Z');
            CREATE FUNCTION fake.now() RETURNS timestamptz LANGUAGE sql STABLE AS 'SELECT value FROM fake.clock';
            """);
        var counters = new SharedCounters(test.Database);
        var key = SHA256.HashData("an address"u8);

        Assert.Equal(10, await PassAsync(10));
        await ClockAsync("10:01:01");
        Assert.Equal(0, await PassAsync(1));
        // At the end of the next window the first one has almost faded. Its own refused call still counts.
        await ClockAsync("10:01:59");
        Assert.Equal(8, await PassAsync(20));

        Task ClockAsync(string time) => test.ExecuteAsync($"UPDATE fake.clock SET value = '2027-05-05T{time}Z'");

        async Task<int> PassAsync(int calls)
        {
            var passed = 0;
            for (var call = 0; call < calls; call++)
                if (await counters.HitAsync(key, TimeSpan.FromMinutes(1), 10, TestContext.Current.CancellationToken) is null) passed++;
            return passed;
        }
    }
}
