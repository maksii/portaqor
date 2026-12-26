namespace Portaqor.Storage;

/// <summary>
/// Deletes old rows of one module. Registered in DI by each module and run by Storage, on one instance at a time for each task.
/// </summary>
internal interface IRetentionTask
{
    /// <summary>For logs.</summary>
    string Name { get; }

    /// <summary>
    /// Second number of the advisory lock that elects the instance. A fixed number for each task, never derived from the name: two versions
    /// run side by side during an upgrade, and two names could meet.
    /// </summary>
    int Lock { get; }

    TimeSpan Every { get; }

    /// <summary>
    /// Deletes one batch in its own short transaction, normally of at most 1,000 rows. An exception is logged and ends this round.
    /// </summary>
    /// <returns>
    /// True when the batch was full, so that more rows are probably waiting: it is called again after a short pause. "More than none" would never
    /// end while new rows expire.
    /// </returns>
    Task<bool> RunBatchAsync(CancellationToken cancellationToken);
}
