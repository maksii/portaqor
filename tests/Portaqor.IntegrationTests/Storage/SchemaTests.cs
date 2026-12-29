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
    [InlineData("ephemeral_state", "environment", "site", "owner")]
    [InlineData("conversation", "environment", "site", "scope", "scope_key", "id", "contact_id", "participants", "contacts", "audience", "content", "expires_at")]
    [InlineData("conversation_entry", "environment", "site", "id", "sequence", "contact_id", "viewer_id", "at", "data")]
    [InlineData("conversation_send", "environment", "site", "id", "contact_id", "request")]
    [InlineData("live_presence", "viewer_id", "environment", "site", "contact_id", "instance_id", "scope", "scope_key", "since", "expires_at")]
    [InlineData("conversation_control", "environment", "site", "scope", "scope_key", "id", "recipients", "remaining")]
    [InlineData("conversation_author", "environment", "site", "id", "viewer_id", "contact_id")]
    [InlineData("conversation_participant", "environment", "site", "id", "viewer_id", "contact_id")]
    [InlineData("conversation_change", "environment", "site", "scope", "scope_key", "id", "kind", "at")]
    [InlineData("live_presence_detail", "environment", "site", "contact_id", "page_id", "scope", "scope_key", "details", "set_at", "expires_at")]
    [InlineData("notification", "id", "environment", "site", "originator_kind", "message_type", "roles", "contacts", "payload", "created_at")]
    [InlineData("notification_receipt", "notification_id", "environment", "site", "contact_id")]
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

    [Fact]
    public async Task A_conversation_counts_distinct_visits_across_small_and_large_groups()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        Assert.True(Assert.IsType<bool>(await test.ScalarAsync("""
            WITH sizes AS (
                SELECT n, ARRAY(SELECT gen_random_uuid() FROM generate_series(1, n)) AS visits
                  FROM unnest(ARRAY[2, 20, 21, 1000]) AS n
            )
            SELECT bool_and(portaqor.conversation_active(visits, visits, n)
                        AND NOT portaqor.conversation_active(visits, visits[1:n-1] || visits[1], n)
                        AND NOT portaqor.conversation_active(visits[1:n-1] || visits[1], visits, n))
              FROM sizes
            """)));
    }

    [Fact]
    public async Task A_receipt_belongs_to_one_contact_at_the_notifications_site_and_dies_with_the_notification()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        var recipient = Guid.NewGuid();
        var id = await SampleRows.InsertAsync(test, "main", recipient, "notice");
        foreach (var (environment, site) in new[] { ("other", "site"), ("main", "other") })
        {
            var failure = await Assert.ThrowsAsync<PostgresException>(() => test.ExecuteAsync($"""
                INSERT INTO portaqor.notification_receipt (notification_id, environment, site, contact_id, acknowledged_at)
                VALUES ('{id}', '{environment}', '{site}', gen_random_uuid(), now())
                """));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, failure.SqlState);
        }

        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => test.ExecuteAsync($"""
            INSERT INTO portaqor.notification_receipt (notification_id, environment, site, contact_id, acknowledged_at)
            VALUES ('{id}', 'main', 'site', '{recipient}', now())
            """));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
        await test.ExecuteAsync("DELETE FROM portaqor.notification");
        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.notification_receipt"));
    }
}
