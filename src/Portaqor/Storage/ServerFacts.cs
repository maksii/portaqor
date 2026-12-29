using System.Data;
using Npgsql;

namespace Portaqor.Storage;

/// <summary>What kind of server a connection leads to.</summary>
/// <param name="IsStandby">Nothing can be written there.</param>
/// <param name="LogsValues">The log of the server receives the values of statements, and with them personal data.</param>
/// <param name="SynchronousCommit">When a commit counts as stored.</param>
/// <param name="User">Role of the connection.</param>
internal sealed record ServerFacts(bool IsStandby, bool LogsValues, string SynchronousCommit, string User)
{
    private const string LogsValuesSql = """
        current_setting('log_parameter_max_length') <> '0'
          AND (current_setting('log_statement') <> 'none' OR current_setting('log_min_duration_statement') <> '-1'
               OR current_setting('log_min_duration_sample') <> '-1' OR current_setting('log_transaction_sample_rate')::float8 > 0
               OR current_setting('log_duration')::boolean)
          OR current_setting('log_parameter_max_length_on_error') <> '0'
          OR coalesce(current_setting('auto_explain.log_min_duration', true), '-1') <> '-1'
             AND coalesce(current_setting('auto_explain.log_parameter_max_length', true), '-1') <> '0'
          OR coalesce(current_setting('pgaudit.log_parameter', true), 'off') = 'on'
        """;

    // Also require zero when statement logging is off, so turning it on does not start recording values.
    private const string PrivateLogs = $"SELECT current_setting('log_parameter_max_length') = '0' AND NOT ({LogsValuesSql})";

    private const string ReadFacts = $"""
        SELECT pg_is_in_recovery() AS read_only,
               ({LogsValuesSql}) AS logs_values,
               current_setting('synchronous_commit') AS synchronous_commit,
               current_user::text
        """;

    public static void CheckLogs(NpgsqlConnection connection)
    {
        using var command = new NpgsqlCommand(PrivateLogs, connection) { CommandTimeout = 5 };
        RequirePrivate(command.ExecuteScalar());
    }

    public static async Task CheckLogsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(PrivateLogs, connection) { CommandTimeout = 5 };
        RequirePrivate(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static void RequirePrivate(object? safe)
    {
        if (safe is not true)
            throw new InvalidOperationException("Portaqor:Database:RequirePrivateLogs requires log_parameter_max_length = 0 and log_parameter_max_length_on_error = 0. Disable parameter logging in auto_explain and pgaudit too.");
    }

    /// <summary>Why Portaqor cannot run there, or null. Ask this first: an older server does not know the settings that are read next.</summary>
    public static string? Refuse(Version server) =>
        server.Major < 16 ? $"PostgreSQL {server.Major} is too old. Portaqor needs 16 or later." : null;

    public static async Task<ServerFacts> ReadAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ReadFacts, connection);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new ServerFacts(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetString(2), reader.GetString(3));
    }
}
