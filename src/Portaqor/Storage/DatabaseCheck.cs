using Npgsql;
using Portaqor.Hosting;

namespace Portaqor.Storage;

/// <summary>
/// Server, schema version and rights. It changes nothing: only the command <c>upgrade</c> touches the schema.
/// </summary>
internal sealed class DatabaseCheck(PostgresDatabase database) : IStartupCheck
{
    private static readonly TimeSpan LongestNotification = TimeSpan.FromSeconds(3);

    public int Order => 10;

    public async Task CheckAsync(StartupReport report, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await database.OpenAsync(cancellationToken);
            if (ServerFacts.Refuse(connection.PostgreSqlVersion) is { } problem) report.Error(problem);
            else await CheckAsync(report, connection, cancellationToken);
        }
        catch (PortaqorException exception) when (exception.InnerException is PostgresException { SqlState: var state } postgres && IsMistake(state))
        {
            report.Error($"PostgreSQL refuses the connection: {DatabaseErrors.Describe(postgres)}. See ConnectionStrings:Portaqor.");
        }
        catch (InvalidOperationException exception)
        {
            // The connection string cannot be read. The text names only its setting.
            report.Error(exception.Message);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            report.Error($"The role of the service lacks rights ({DatabaseErrors.Describe(exception)}). Run the command: upgrade --service-role NAME");
        }
    }

    /// <summary>Wrong password, role or database. Waiting would not help.</summary>
    private static bool IsMistake(string state) =>
        state is PostgresErrorCodes.InvalidPassword or PostgresErrorCodes.InvalidAuthorizationSpecification or PostgresErrorCodes.InvalidCatalogName;

    private async Task CheckAsync(StartupReport report, NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var facts = await ServerFacts.ReadAsync(connection, cancellationToken);
        if (facts.IsStandby)
        {
            report.Waiting("PostgreSQL is a standby, and nothing can be stored there. The connection string must lead to the primary server.");
            return;
        }

        if (await SchemaVersion.FindProblemAsync(connection, cancellationToken) is { } problem)
        {
            report.Error(problem);
            return;
        }

        var missing = await ServiceRole.FindMissingAsync(connection, cancellationToken);
        if (missing.Count > 0)
        {
            report.Error($"The role {facts.User} lacks rights on {missing.Count} tables, first {missing[0]}. Run the command: upgrade --service-role {facts.User}");
            return;
        }

        if (facts.LogsValues)
        {
            report.Warning("PostgreSQL writes the values of statements into its log, and with them personal data. "
                + "Set log_parameter_max_length = 0 and log_parameter_max_length_on_error = 0, also for auto_explain and pgaudit.");
        }

        if (facts.SynchronousCommit == "off")
            report.Warning("synchronous_commit is off, so a crash of PostgreSQL loses the last finished work. Portaqor then runs jobs again that had ended.");
        if (!await AreNotificationsDeliveredAsync(connection, cancellationToken))
        {
            report.Warning("Notifications of PostgreSQL do not arrive, so changes reach other instances and pages late. "
                + "Behind a connection pooler set Portaqor:Database:DirectConnectionString.");
        }
    }

    private async Task<bool> AreNotificationsDeliveredAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            await using var direct = await database.OpenDirectAsync("check", 0, cancellationToken);
            await using (var listen = new NpgsqlCommand($"LISTEN {ChangeSignal.Channel}", direct)) await listen.ExecuteNonQueryAsync(cancellationToken);
            // No subscriber has a prefix like this.
            await using (var notify = new NpgsqlCommand($"SELECT pg_notify('{ChangeSignal.Channel}', 'startup')", connection)) await notify.ExecuteNonQueryAsync(cancellationToken);
            return await direct.WaitAsync(LongestNotification, cancellationToken);
        }
        catch (Exception exception) when (exception is PortaqorException or NpgsqlException)
        {
            return false;
        }
    }
}
