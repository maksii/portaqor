using Npgsql;

namespace Portaqor.Storage;

/// <summary>
/// The rights of the role that the service signs in with. It does not own the schema, so a stolen password of the service cannot change it.
/// </summary>
internal static class ServiceRole
{
    /// <summary>Column <c>privileges</c> of each table: what the service needs there.</summary>
    private const string Tables = """
        (SELECT c.oid, c.oid::regclass::text AS name,
                CASE WHEN c.relname = 'schema_version' THEN '{SELECT}'::text[]
                     WHEN c.relispartition THEN '{SELECT,INSERT,TRUNCATE}'
                     ELSE '{SELECT,INSERT,UPDATE,DELETE}' END AS privileges
           FROM pg_class c
          WHERE c.relnamespace = 'portaqor'::regnamespace AND c.relkind = 'r') t
          CROSS JOIN LATERAL unnest(t.privileges) AS r (privilege)
        """;

    private static readonly string[] Settings =
        ["statement_timeout = '30s'", "lock_timeout = '5s'", "idle_in_transaction_session_timeout = '15s'", "jit = off"];

    /// <summary>Tables of which the role of this connection lacks a right, such as <c>portaqor.job (DELETE)</c>.</summary>
    public static async Task<IReadOnlyList<string>> FindMissingAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT coalesce(array_agg(text ORDER BY text), ARRAY[]::text[]) FROM (
                SELECT t.name || ' (' || string_agg(r.privilege, ', ' ORDER BY r.privilege) || ')' AS text
                  FROM {Tables}
                 WHERE NOT has_table_privilege(t.oid, r.privilege) GROUP BY t.name) missing
            """, connection);
        return (string[])(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Gives a role what it lacks. A needless GRANT can fail while a running service empties a partition.</summary>
    public static Task GrantAsync(NpgsqlConnection connection, string role, CancellationToken cancellationToken) => RunAsync(
        connection,
        role,
        $"""
        DO $$
        DECLARE
            service text := current_setting('portaqor.service_role');
            item    record;
        BEGIN
            IF NOT has_schema_privilege(service, 'portaqor', 'USAGE') THEN
                EXECUTE format('GRANT USAGE ON SCHEMA portaqor TO %I', service);
            END IF;
            FOR item IN
                SELECT t.name, r.privilege FROM {Tables} WHERE NOT has_table_privilege(service, t.oid, r.privilege) ORDER BY 1, 2
            LOOP
                EXECUTE format('GRANT %s ON TABLE %s TO %I', item.privilege, item.name, service);
            END LOOP;
        END
        $$
        """,
        cancellationToken);

    /// <summary>
    /// Time limits for everything the role does in this database. Only a superuser, or a role with CREATEROLE and the admin option for it, may set them.
    /// </summary>
    /// <returns>Empty, or the statements that an administrator has to run.</returns>
    public static async Task<IReadOnlyList<string>> ConfigureAsync(NpgsqlConnection connection, string role, CancellationToken cancellationToken)
    {
        await using var format = new NpgsqlCommand(
            "SELECT array_agg(format('ALTER ROLE %I IN DATABASE %I SET ', $1, current_database()) || setting ORDER BY setting) FROM unnest($2) setting", connection)
        {
            Parameters = { new NpgsqlParameter<string> { TypedValue = role }, new NpgsqlParameter<string[]> { TypedValue = Settings } },
        };
        var statements = (string[])(await format.ExecuteScalarAsync(cancellationToken))!;
        await using var batch = new NpgsqlBatch(connection);
        // PostgreSQL has quoted both names.
        foreach (var statement in statements) batch.BatchCommands.Add(new NpgsqlBatchCommand(statement));
        try
        {
            await batch.ExecuteNonQueryAsync(cancellationToken);
            return [];
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            return statements;
        }
    }

    private static async Task RunAsync(NpgsqlConnection connection, string role, string sql, CancellationToken cancellationToken)
    {
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands =
            {
                // DO takes no parameters.
                new NpgsqlBatchCommand("SELECT set_config('portaqor.service_role', $1, true)") { Parameters = { new NpgsqlParameter<string> { TypedValue = role } } },
                new NpgsqlBatchCommand(sql),
            },
        };
        await batch.ExecuteNonQueryAsync(cancellationToken);
    }
}
