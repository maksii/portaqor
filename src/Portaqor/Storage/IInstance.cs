namespace Portaqor.Storage;

/// <summary>
/// This process in the table <c>instance</c>. Singleton. Storage writes the row every 15 seconds with the job types of every
/// <see cref="Traverse.IWorkSource"/> and the usage of every <see cref="Hosting.IDependencyHealth"/>.
/// </summary>
internal interface IInstance
{
    /// <summary>Made once for each process. For <see cref="JobLease"/>, claims and renewals.</summary>
    Guid Id { get; }

    /// <summary>Job slots of all living instances, for the share of one site. Before the first answer the slots of this one.</summary>
    int LivingSlots { get; }

    /// <summary>
    /// Scopes with <c>announceChanges</c> whose changes a living instance does not tell: one of an older version, or of an application that did not have the
    /// option yet. Empty before the first answer.
    /// </summary>
    IReadOnlyList<string> SilentScopes { get; }

    /// <summary>
    /// Ends when the other instances and the triggers of the database can see what this one looks after. No job may run before: the work after its end
    /// would not be queued.
    /// </summary>
    Task Announced { get; }
}
