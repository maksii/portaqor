using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using Npgsql;

namespace Portaqor.Storage;

/// <summary>What an error of PostgreSQL means. The six own codes are raised by the function <c>portaqor.require</c>.</summary>
internal static class DatabaseErrors
{
    /// <summary>The job belongs to another worker now. Stop the handler and write nothing.</summary>
    public const string JobLost = "PQ001";

    /// <summary>A limit is reached.</summary>
    public const string LimitReached = "PQ002";

    /// <summary>The request key belongs to another call. Read the stored answer.</summary>
    public const string KeyTaken = "PQ003";

    /// <summary>The state does not allow this, for example an input for a job that has ended.</summary>
    public const string WrongState = "PQ004";

    /// <summary>Other work has the lock from <c>Exclusive</c> that a new job needs.</summary>
    public const string LockBusy = "PQ005";

    /// <summary>The job has said that it is too late to cancel it.</summary>
    public const string CancelClosed = "PQ006";

    /// <summary>The unique index that keeps jobs with <c>OneAtATime</c> apart.</summary>
    private const string SingleJob = "job_single";

    /// <summary>Another job with the same key of <c>OneAtATime</c> is unfinished. Such an error is a <see cref="ErrorCode.Conflict"/> for everybody who does not ask.</summary>
    public static bool IsSecondJob(Exception exception) =>
        exception is PortaqorException { Code: ErrorCode.Conflict, InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: SingleJob } };

    /// <summary>Other work has the lock of a new job.</summary>
    public static bool IsLockBusy(Exception exception) =>
        exception is PortaqorException { Code: ErrorCode.Conflict, InnerException: PostgresException { SqlState: LockBusy } };

    /// <summary>Two transactions met. Nothing was stored, so the same batch can be sent again.</summary>
    public static bool CanRepeat(Exception exception) => exception is PostgresException
    {
        SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.LockNotAvailable,
    };

    /// <summary>
    /// A statement was refused because of rows that are stored: one of the own codes, or a key that exists. After a lost answer this can be the
    /// work of the first batch itself.
    /// </summary>
    public static bool IsRefusal(PostgresException exception) =>
        exception.SqlState is JobLost or LimitReached or KeyTaken or WrongState or LockBusy or CancelClosed or PostgresErrorCodes.UniqueViolation;

    /// <summary>The connection broke or the server went away. It is not known whether a commit happened.</summary>
    public static bool IsLostConnection(Exception exception) => exception switch
    {
        // 57P01 to 57P03: shutdown, crash, starting. 08: connection. 53300: no connection left. PANIC: the server ends everything, for example
        // because it cannot write its log, and then recovers.
        PostgresException postgres => postgres.SqlState.StartsWith("57P0", StringComparison.Ordinal)
            || postgres.SqlState.StartsWith("08", StringComparison.Ordinal) || postgres.SqlState == PostgresErrorCodes.TooManyConnections
            || postgres.InvariantSeverity == "PANIC",
        NpgsqlException => true,
        IOException or SocketException or TimeoutException => true,
        _ => false,
    };

    /// <summary>
    /// The server answers, but cannot do the work now: it is out of disk space or memory (53), its files fail (58), or it takes no writes,
    /// which a full managed server and a standby do (25006). The statement had no effect. All of this passes without a change of Portaqor,
    /// so it is an outage and not a mistake.
    /// </summary>
    public static bool IsExhausted(Exception exception) => exception is PostgresException postgres
        && (postgres.SqlState.StartsWith("53", StringComparison.Ordinal) || postgres.SqlState.StartsWith("58", StringComparison.Ordinal)
            || postgres.SqlState == PostgresErrorCodes.ReadOnlySqlTransaction);

    /// <summary>
    /// For people: the code, and the message when it can only name parts of the server or the schema. The messages of all other classes can repeat
    /// stored values.
    /// </summary>
    public static string Describe(PostgresException exception) => exception.SqlState[..2] is "28" or "3D" or "3F" or "42" or "53" or "55" or "57"
        ? $"{exception.SqlState}: {exception.MessageText}"
        : string.Join(' ', new[] { exception.SqlState, exception.TableName, exception.ConstraintName }.Where(part => !string.IsNullOrEmpty(part)));

    /// <summary>
    /// Translates an error for the caller of a module. Returns false for errors that are mistakes in Portaqor, for example a wrong
    /// statement; they stay as they are and are reported as <see cref="ErrorCode.Failed"/>.
    /// </summary>
    public static bool TryTranslate(Exception exception, [NotNullWhen(true)] out Exception? translated)
    {
        translated = exception switch
        {
            PostgresException { SqlState: JobLost } => new JobLostException(exception),
            PostgresException { SqlState: LimitReached } => new PortaqorException(ErrorCode.Limited, "A stored limit is reached.", exception),
            PostgresException { SqlState: KeyTaken } => new KeyTakenException(exception),
            PostgresException { SqlState: WrongState } => new PortaqorException(ErrorCode.Conflict, "The stored state does not allow this.", exception),
            PostgresException { SqlState: CancelClosed } =>
                new PortaqorException(ErrorCode.Conflict, "The job cannot be cancelled any more.", exception) { Reason = Traverse.JobControl.TooLate },
            PostgresException { SqlState: LockBusy } =>
                new PortaqorException(ErrorCode.Conflict, "Other work holds the lock from Exclusive that the new job needs.", exception) { Reason = Traverse.ExclusiveLocks.Busy },
            PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: SingleJob } =>
                new PortaqorException(ErrorCode.Conflict, "Another job with the same key of OneAtATime has not ended yet.", exception),
            PostgresException { SqlState: PostgresErrorCodes.QueryCanceled } => new PortaqorException(ErrorCode.Unavailable, "PostgreSQL took too long.", exception),
            _ when CanRepeat(exception) => new PortaqorException(ErrorCode.Unavailable, "PostgreSQL is too busy.", exception),
            _ when IsLostConnection(exception) => new PortaqorException(ErrorCode.Unavailable, "PostgreSQL cannot be reached.", exception),
            _ when IsExhausted(exception) => new PortaqorException(ErrorCode.Unavailable, "PostgreSQL cannot store or read at the moment.", exception),
            _ => null,
        };
        return translated is not null;
    }
}

/// <summary>This worker no longer owns the job. Nothing was stored, and nothing may be stored any more.</summary>
internal sealed class JobLostException(Exception? innerException = null) : Exception("The job belongs to another worker.", innerException);

/// <summary>Another call has the same request key. Nothing was stored.</summary>
internal sealed class KeyTakenException(Exception? innerException = null) : Exception("The request key is taken.", innerException);
