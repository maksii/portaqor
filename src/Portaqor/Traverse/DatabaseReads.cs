using Npgsql;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>Statements outside a unit of work: reads, and the claims, renewals and sweeps of the engine.</summary>
internal static class DatabaseReads
{
    public static T? Get<T>(this NpgsqlDataReader reader, int ordinal) where T : class => reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<T>(ordinal);

    public static Task<List<T>> QueryAsync<T>(
        this IDatabase database, string sql, NpgsqlParameter[] parameters, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken) =>
        database.QueryAsync([(sql, parameters)], read, cancellationToken);

    /// <summary>
    /// Sends the statements as one batch, which PostgreSQL runs as one transaction, and returns the rows of the last one. When PostgreSQL cannot
    /// answer it throws <see cref="ErrorCode.Unavailable"/>.
    /// </summary>
    /// <remarks><c>statements</c>: Each must have a result, because Npgsql leaves out those without one.</remarks>
    public static async Task<List<T>> QueryAsync<T>(
        this IDatabase database, IReadOnlyList<(string Sql, NpgsqlParameter[] Parameters)> statements, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await database.OpenAsync(cancellationToken);
            await using var batch = connection.CreateBatch();
            foreach (var (sql, parameters) in statements)
            {
                var command = new NpgsqlBatchCommand(sql);
                foreach (var parameter in parameters) command.Parameters.Add(parameter);
                batch.BatchCommands.Add(command);
            }

            await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
            for (var skipped = 1; skipped < statements.Count; skipped++) await reader.NextResultAsync(cancellationToken);
            var rows = new List<T>();
            while (await reader.ReadAsync(cancellationToken)) rows.Add(read(reader));
            // An error of the commit arrives only here.
            await reader.NextResultAsync(cancellationToken);
            return rows;
        }
        catch (Exception exception) when (DatabaseErrors.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }
}
