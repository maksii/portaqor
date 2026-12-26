using Npgsql;
using Portaqor.Hosting;

namespace Portaqor.Storage;

/// <summary>
/// Asks PostgreSQL whether it takes writes. A server that only reads cannot serve: a managed server with full storage is one, and so is a
/// standby. A full disk shows only when something is written, so this question does not find it.
/// </summary>
internal sealed class DatabaseHealth(IDatabase database) : IDependencyHealth
{
    public string Name => "postgresql";

    public IReadOnlyDictionary<string, long> Usage => new Dictionary<string, long>();

    public async ValueTask<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT current_setting('transaction_read_only')", connection);
        return await command.ExecuteScalarAsync(cancellationToken) is "off";
    }
}
