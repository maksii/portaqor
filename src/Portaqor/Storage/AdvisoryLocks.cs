using Npgsql;

namespace Portaqor.Storage;

/// <summary>Locks for the whole deployment: the pair of this number and a small one. Retention tasks have their own from 9 up.</summary>
internal static class AdvisoryLocks
{
    public const int Space = 1347375700;

    public const int Upgrade = 1;

    /// <summary>A new key of ASP.NET Core Data Protection. 2 is the claim of jobs, 3 the space of temporary files.</summary>
    public const int ProtectionKey = 4;

    /// <summary>Of the retention task that empties temporary files, in the module Files.</summary>
    public const int FileSweep = 9;

    /// <summary>
    /// True for one instance, until its transaction ends. The other statements of the batch then still run, so they must be harmless when several
    /// instances run them.
    /// </summary>
    public static NpgsqlBatchCommand Elect(int number) =>
        new($"SELECT pg_try_advisory_xact_lock({Space}, $1)") { Parameters = { new NpgsqlParameter<int> { TypedValue = number } } };
}
