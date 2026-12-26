using Npgsql;

namespace Portaqor.IntegrationTests.Admin;

/// <summary>What the tests read and change in the database.</summary>
internal static class StaffRows
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static async Task<int> ExecuteAsync(this NpgsqlDataSource source, string sql, params object[] values)
    {
        await using var command = Command(source, sql, values);
        return await command.ExecuteNonQueryAsync(Token);
    }

    public static async Task<T?> ScalarAsync<T>(this NpgsqlDataSource source, string sql, params object[] values)
    {
        await using var command = Command(source, sql, values);
        return await command.ExecuteScalarAsync(Token) is T value ? value : default;
    }

    /// <summary>The newest audit entry of an action.</summary>
    public static async Task<(string? Person, string? Outcome, Guid? Job, string? Detail, string? Reference)> AuditAsync(this NpgsqlDataSource source, string action)
    {
        await using var command = Command(
            source,
            "SELECT originator_name, outcome, job_id, detail::text, reference FROM portaqor.audit_entry WHERE operation = $1 AND originator_kind = 'staff' ORDER BY id DESC LIMIT 1",
            [$"staff {action}"]);
        await using var reader = await command.ExecuteReaderAsync(Token);
        return !await reader.ReadAsync(Token) ? default
            : (reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4));
    }

    /// <summary>As if the role had been confirmed that long ago.</summary>
    public static Task<int> AgeRoleAsync(this NpgsqlDataSource source, TimeSpan age) => source.ExecuteAsync("UPDATE portaqor.staff_session SET role_checked_at = now() - $1", age);

    private static NpgsqlCommand Command(NpgsqlDataSource source, string sql, object[] values)
    {
        var command = source.CreateCommand(sql);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return command;
    }
}
