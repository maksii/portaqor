using Npgsql;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Storage;

public sealed class SchemaTests(PostgresFixture postgres)
{
    /// <summary>
    /// Columns that a row cannot do without. An audit entry and a refused request can be about the service itself, and then have no site.
    /// </summary>
    [Theory]
    [InlineData("job", "environment", "site", "originator_kind")]
    [InlineData("audit_entry", "environment", "originator_kind")]
    [InlineData("request_problem", "environment", "originator_kind")]
    [InlineData("shared_state", "environment", "site", "owner")]
    [InlineData("live_presence", "environment", "site", "contact_id", "instance_id", "scope", "scope_key", "expires_at")]
    [InlineData("incoming_event", "environment", "site", "caller")]
    [InlineData("request_key", "environment", "site")]
    [InlineData("event", "environment")]
    [InlineData("webhook_delivery", "environment", "site")]
    [InlineData("temporary_file", "environment", "site", "owner_key")]
    [InlineData("schedule", "environment", "site")]
    public async Task A_row_always_says_where_it_belongs(string table, params string[] columns)
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));

        var required = (string[])(await test.ScalarAsync(
            "SELECT array_agg(attname::text) FROM pg_attribute WHERE attrelid = ('portaqor.' || $1)::regclass AND attnotnull AND attname::text = ANY ($2)",
            new NpgsqlParameter<string> { TypedValue = table }, new NpgsqlParameter<string[]> { TypedValue = columns }))!;

        Assert.Equal(columns.Order(), required.Order());
    }
}
