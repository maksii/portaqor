using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Configuration;

namespace Portaqor.Storage;

/// <summary>The two pools, and the settings of connections that stay outside them.</summary>
internal sealed partial class PostgresDatabase(PortaqorSettings settings, ILogger<PostgresDatabase> logger) : IDatabase, IDisposable
{
    // The operator can replace each of these, for example Max Auto Prepare=0 behind an old connection pooler.
    private const string Defaults = "Max Auto Prepare=100;Write Buffer Size=32768;No Reset On Close=true;Timeout=5;Application Name=Portaqor;";

    private readonly Lock _lock = new();
    private readonly List<NpgsqlDataSource> _all = [];
    private volatile Pools? _pools;
    private volatile bool _isDown;

    public NpgsqlDataSource Source => Current().Source;

    public NpgsqlDataSource Unprepared => Current().Unprepared;

    public bool IsAvailable => !_isDown;

    public async ValueTask<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        try
        {
            var connection = await Source.OpenConnectionAsync(cancellationToken);
            if (_isDown)
            {
                _isDown = false;
                LogWorks(logger);
            }

            return connection;
        }
        catch (Exception exception) when (IsOutage(exception))
        {
            if (!_isDown)
            {
                _isDown = true;
                LogLost(logger, Reason(exception));
            }

            throw Unavailable(exception);
        }
    }

    /// <summary>
    /// A connection past a pooler, for LISTEN and for the upgrade. It has no pool, so what it sets for its session ends with it. Throws like
    /// <see cref="OpenAsync"/>.
    /// </summary>
    /// <param name="purpose">Follows the application name, so an administrator sees what the connection is for.</param>
    /// <param name="keepAliveSeconds">How often a connection that only waits asks whether the server is still there. 0: never.</param>
    /// <param name="cancellationToken">Ends waiting.</param>
    public async Task<NpgsqlConnection> OpenDirectAsync(string purpose, int keepAliveSeconds, CancellationToken cancellationToken)
    {
        var secret = settings.Database.DirectConnection.IsSet ? settings.Database.DirectConnection : settings.Database.Connection;
        var text = Read(secret.Path, secret.Value);
        text.Pooling = false;
        text.MaxAutoPrepare = 0;
        text.KeepAlive = keepAliveSeconds;
        text.ApplicationName += " " + purpose;
        var connection = new NpgsqlConnection(text.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            if (settings.Database.RequirePrivateLogs) await ServerFacts.CheckLogsAsync(connection, cancellationToken);
            return connection;
        }
        catch (Exception exception)
        {
            await connection.DisposeAsync();
            if (IsOutage(exception)) throw Unavailable(exception);
            throw;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var source in _all) source.Dispose();
        }
    }

    private static bool IsOutage(Exception exception) => exception is NpgsqlException || DatabaseErrors.IsLostConnection(exception);

    private static PortaqorException Unavailable(Exception exception) =>
        new(ErrorCode.Unavailable, exception is PostgresException { SqlState: PostgresErrorCodes.InvalidCatalogName }
            // The server answers, so "cannot be reached" would send people to look at the network.
            ? "The database does not exist. Create it on the PostgreSQL server first, with CREATE DATABASE."
            : $"PostgreSQL cannot be reached: {Reason(exception)}", exception);

    private static string Reason(Exception exception) =>
        exception is PostgresException postgres ? $"it answered with the error {postgres.SqlState}." : exception.GetType().Name + (exception.InnerException is { } inner ? $", {inner.GetType().Name}." : ".");

    private static NpgsqlConnectionStringBuilder Read(string path, string text)
    {
        try
        {
            // The last value of a key counts. Error details would bring stored values into logs.
            return new NpgsqlConnectionStringBuilder(Defaults + text) { IncludeErrorDetail = false };
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            // The message of the exception can repeat a part of the text.
            throw new InvalidOperationException($"{path} is not a connection string for PostgreSQL.");
        }
    }

    /// <summary>The pools for the connection string of this moment, so a replaced password, user or server needs no restart.</summary>
    private Pools Current()
    {
        var values = settings.Database.Connection.Values;
        if (_pools is { } pools && (values.Count == 0 || pools.Text == values[0])) return pools;
        lock (_lock)
        {
            if (_pools is { } known)
            {
                if (known.Text == values[0]) return known;
                try
                {
                    _pools = Create(values[0]);
                    // Only its idle connections. Whoever has just asked for the old pool can still use it.
                    known.Source.Clear();
                    known.Unprepared.Clear();
                    LogReplaced(logger, settings.Database.Connection.Path);
                }
                catch (InvalidOperationException exception)
                {
                    _pools = known with { Text = values[0] };
                    LogRefused(logger, exception.Message);
                }
            }
            else
            {
                _pools = Create(settings.Database.Connection.Value);
            }

            return _pools;
        }
    }

    private Pools Create(string text)
    {
        var path = settings.Database.Connection.Path;
        var prepared = Read(path, text);
        var unprepared = new NpgsqlConnectionStringBuilder(prepared.ConnectionString) { MaxAutoPrepare = 0, MaxPoolSize = Math.Min(20, prepared.MaxPoolSize), MinPoolSize = 0 };
        try
        {
            var pools = new Pools(text, Pool(prepared), Pool(unprepared));
            _all.AddRange([pools.Source, pools.Unprepared]);
            return pools;
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException($"{path} is not a complete connection string for PostgreSQL. It needs at least a host.");
        }
    }

    // Check once per physical connection, including after failover or replacement of a secret.
    // The synchronous path serves ASP.NET Core Data Protection.
    private NpgsqlDataSource Pool(NpgsqlConnectionStringBuilder connection)
    {
        if (!settings.Database.RequirePrivateLogs) return NpgsqlDataSource.Create(connection);
        return new NpgsqlDataSourceBuilder(connection.ConnectionString)
            .UsePhysicalConnectionInitializer(ServerFacts.CheckLogs, opened => ServerFacts.CheckLogsAsync(opened, CancellationToken.None))
            .Build();
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "PostgreSQL cannot be reached: {Reason}")]
    private static partial void LogLost(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "PostgreSQL can be reached again.")]
    private static partial void LogWorks(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Path} was replaced. New connections use it.")]
    private static partial void LogReplaced(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Error, Message = "The replaced setting is not used: {Problem}")]
    private static partial void LogRefused(ILogger logger, string problem);

    private sealed record Pools(string Text, NpgsqlDataSource Source, NpgsqlDataSource Unprepared);
}
