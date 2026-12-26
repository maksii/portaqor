using Npgsql;
using Portaqor.Storage;

namespace Portaqor.Files;

/// <summary>
/// Runs statements that change nothing more when they are sent twice, and sends them again after a broken connection. After a restart of
/// PostgreSQL the pools are full of such connections, and a file whose deletion failed there would stay for an hour.
/// </summary>
internal static class Repeatable
{
    private const int MaxTries = 3;

    /// <param name="open">Takes a connection from a pool.</param>
    /// <param name="run">Everything in it is sent again.</param>
    /// <param name="cancellationToken">Ends waiting.</param>
    public static async Task<T> RunAsync<T>(
        Func<CancellationToken, ValueTask<NpgsqlConnection>> open, Func<NpgsqlConnection, CancellationToken, Task<T>> run, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = await open(cancellationToken);
                return await run(connection, cancellationToken);
            }
            catch (Exception exception) when (attempt < MaxTries && (exception is PortaqorException { Code: ErrorCode.Unavailable } || DatabaseErrors.IsLostConnection(exception)))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 << attempt), cancellationToken);
            }
            catch (Exception exception) when (DatabaseErrors.TryTranslate(exception, out var translated))
            {
                throw translated;
            }
        }
    }
}
