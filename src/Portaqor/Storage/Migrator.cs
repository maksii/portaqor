using Npgsql;

namespace Portaqor.Storage;

/// <summary>Brings the database to the newest schema, while services of this version and of the one before run on it.</summary>
internal sealed class Migrator(PostgresDatabase database, TimeProvider time)
{
    /// <summary>For another upgrade that runs, and for a table that is never free.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Runs the files that this database does not have yet. Several can run at the same time; the second waits and then finds nothing to do.
    /// </summary>
    /// <param name="migrations">All files, in order.</param>
    /// <param name="serviceRole">An existing role that gets the rights of the service, or null.</param>
    /// <param name="report">Gets one line for each thing that people should know.</param>
    /// <param name="cancellationToken">Ends it between or during files. What is applied stays.</param>
    /// <exception cref="PortaqorException">With a text for people.</exception>
    public async Task RunAsync(IReadOnlyList<Migration> migrations, string? serviceRole, Action<string> report, CancellationToken cancellationToken)
    {
        // The lock belongs to this connection. When it breaks, the transaction of the running file is gone as well.
        await using var connection = await database.OpenDirectAsync("upgrade", 30, cancellationToken);
        var action = "The upgrade";
        try
        {
            if (ServerFacts.Refuse(connection.PostgreSqlVersion) is { } problem) throw new PortaqorException(ErrorCode.Failed, problem);
            // Building an index can take hours, also when the role has the limits of the service.
            await ExecuteAsync(connection, "SET statement_timeout = 0; SET lock_timeout = 0; SET idle_in_transaction_session_timeout = 0", cancellationToken);
            await LockAsync(connection, report, cancellationToken);
            var applied = await ReadAppliedAsync(connection, cancellationToken);
            foreach (var migration in migrations)
            {
                action = migration.Name;
                if (applied.TryGetValue(migration.Version, out var checksum))
                {
                    if (!checksum.AsSpan().SequenceEqual(migration.Checksum))
                        throw new PortaqorException(ErrorCode.Failed, $"{migration.Name} is not the file that this database was made with. Nothing was changed.");
                    continue;
                }

                await ApplyAsync(connection, migration, cancellationToken);
                report($"{migration.Name} is applied.");
            }

            report($"The database has version {Math.Max(migrations[^1].Version, applied.Keys.DefaultIfEmpty().Max())}.");
            if (serviceRole is null) return;
            action = $"The rights of {serviceRole}";
            await ServiceRole.GrantAsync(connection, serviceRole, cancellationToken);
            report($"{serviceRole} has the rights of the service.");
            action = $"The settings of {serviceRole}";
            var open = await ServiceRole.ConfigureAsync(connection, serviceRole, cancellationToken);
            if (open.Count == 0) return;
            report($"The time limits of {serviceRole} could NOT be set, because this role may not change it. Everything else is done. "
                + "An administrator has to run this once:");
            foreach (var statement in open) report($"  {statement};");
        }
        catch (PostgresException exception)
        {
            throw new PortaqorException(ErrorCode.Failed, $"{action} failed. PostgreSQL answered {DatabaseErrors.Describe(exception)}", exception);
        }
        catch (Exception exception) when (DatabaseErrors.IsLostConnection(exception))
        {
            throw new PortaqorException(ErrorCode.Unavailable, $"{action} was interrupted, because the connection to PostgreSQL is lost. Run the command again.", exception);
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<Dictionary<int, byte[]>> ReadAppliedAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var applied = new Dictionary<int, byte[]>();
        await using (var exists = new NpgsqlCommand("SELECT to_regclass('portaqor.schema_version') IS NOT NULL", connection))
        {
            if (await exists.ExecuteScalarAsync(cancellationToken) is not true) return applied;
        }

        await using var command = new NpgsqlCommand("SELECT version, checksum FROM portaqor.schema_version", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) applied.Add(reader.GetInt32(0), reader.GetFieldValue<byte[]>(1));
        return applied;
    }

    private static async Task RecordAsync(NpgsqlConnection connection, Migration migration, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "INSERT INTO portaqor.schema_version (version, name, checksum, compatible_from, applied_by) VALUES ($1, $2, $3, $4, current_user)", connection)
        {
            Parameters =
            {
                new NpgsqlParameter<int> { TypedValue = migration.Version },
                new NpgsqlParameter<string> { TypedValue = migration.Name },
                new NpgsqlParameter<byte[]> { TypedValue = migration.Checksum },
                new NpgsqlParameter<int> { TypedValue = migration.CompatibleFrom },
            },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>An interrupted CREATE INDEX CONCURRENTLY leaves an index that costs time and is never used.</summary>
    private static async Task DropInvalidIndexesAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        string[] names;
        await using (var command = new NpgsqlCommand("""
            SELECT coalesce(array_agg(i.indexrelid::regclass::text), ARRAY[]::text[])
              FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid
             WHERE c.relnamespace = 'portaqor'::regnamespace AND NOT i.indisvalid
            """, connection))
        {
            names = (string[])(await command.ExecuteScalarAsync(cancellationToken))!;
        }

        // regclass has quoted the names.
        foreach (var name in names) await ExecuteAsync(connection, $"DROP INDEX CONCURRENTLY IF EXISTS {name}", cancellationToken);
    }

    private async Task LockAsync(NpgsqlConnection connection, Action<string> report, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT pg_try_advisory_lock({AdvisoryLocks.Space}, {AdvisoryLocks.Upgrade})", connection);
        var start = time.GetTimestamp();
        for (var i = 0; await command.ExecuteScalarAsync(cancellationToken) is not true; i++)
        {
            if (i == 0) report("Another upgrade runs. Waiting for it.");
            if (time.GetElapsedTime(start) > Longest) throw new PortaqorException(ErrorCode.Failed, "The other upgrade did not end. Nothing was changed.");
            await Task.Delay(TimeSpan.FromMilliseconds(500), time, cancellationToken);
        }
    }

    private async Task ApplyAsync(NpgsqlConnection connection, Migration migration, CancellationToken cancellationToken)
    {
        var start = time.GetTimestamp();
        while (true)
        {
            try
            {
                if (migration.InTransaction)
                {
                    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                    // While an ALTER TABLE waits for its lock, every statement on that table waits behind it. This is the longest pause that an upgrade causes.
                    await ExecuteAsync(connection, "SET LOCAL lock_timeout = '1s'", cancellationToken);
                    await ExecuteAsync(connection, migration.Text, cancellationToken);
                    await RecordAsync(connection, migration, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }
                else
                {
                    await DropInvalidIndexesAsync(connection, cancellationToken);
                    await ExecuteAsync(connection, migration.Text, cancellationToken);
                    await RecordAsync(connection, migration, cancellationToken);
                }

                return;
            }
            catch (PostgresException exception) when (DatabaseErrors.CanRepeat(exception) && time.GetElapsedTime(start) < Longest)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(500, 2000)), time, cancellationToken);
            }
        }
    }
}
