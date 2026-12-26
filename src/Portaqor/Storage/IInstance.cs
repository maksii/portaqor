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
}
