using Npgsql;

namespace Portaqor.Storage;

/// <summary>The PostgreSQL database. Singleton, safe for concurrent use.</summary>
internal interface IDatabase
{
    /// <summary>
    /// The pool. Its connection string has the settings that the statements of the product rely on, and it reads a replaced secret by itself. For
    /// reads outside a unit of work; whoever takes a connection disposes it. Never disposed by callers.
    /// </summary>
    NpgsqlDataSource Source { get; }

    /// <summary>
    /// The same settings and password without automatic preparation, and a small pool. For statements whose text differs by file slot: their
    /// 256 texts would push the statements of jobs out of the cache of prepared statements.
    /// </summary>
    NpgsqlDataSource Unprepared { get; }

    /// <summary>
    /// False from the first connection error until a connection works again. Only a hint for health and for answering 503 early;
    /// a call that needs the database still tries.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Opens a connection from the pool; the caller disposes it. When PostgreSQL cannot be reached it throws
    /// <see cref="PortaqorException"/> with <see cref="ErrorCode.Unavailable"/> within the connection timeout.
    /// </summary>
    ValueTask<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken);
}
