using Npgsql;

namespace Portaqor.Storage;

/// <summary>Whether this service and the schema of the database fit together.</summary>
internal static class SchemaVersion
{
    /// <summary>Null, or what people have to do. It changes nothing.</summary>
    public static async Task<string?> FindProblemAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using (var exists = new NpgsqlCommand("SELECT to_regclass('portaqor.schema_version') IS NOT NULL", connection))
        {
            if (await exists.ExecuteScalarAsync(cancellationToken) is not true) return "The database has no schema for Portaqor. Run the command: upgrade";
        }

        await using var command = new NpgsqlCommand("SELECT version, compatible_from FROM portaqor.schema_version ORDER BY version DESC LIMIT 1", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var (version, compatibleFrom) = await reader.ReadAsync(cancellationToken) ? (reader.GetInt32(0), reader.GetInt32(1)) : (0, 0);
        if (version < Migration.Newest) return $"The database has version {version}, and this service needs {Migration.Newest}. Run the command: upgrade";
        // An older service runs on a newer database as long as that database says so.
        return compatibleFrom > Migration.Newest
            ? $"The database has version {version} and supports services from version {compatibleFrom}. This service is made for version {Migration.Newest} and is too old."
            : null;
    }

    /// <summary>For commands: a connection to a database that this version can work with.</summary>
    /// <exception cref="PortaqorException">With the same text.</exception>
    public static async Task<NpgsqlConnection> OpenCheckedAsync(IDatabase database, CancellationToken cancellationToken)
    {
        var connection = await database.OpenAsync(cancellationToken);
        try
        {
            if (await FindProblemAsync(connection, cancellationToken) is { } problem) throw new PortaqorException(ErrorCode.Failed, problem);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
