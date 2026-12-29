using Portaqor.Calls;
using Portaqor.Storage;

namespace Portaqor.Vestige;

/// <summary>
/// The audit. Singleton, safe for concurrent use.
/// </summary>
/// <remarks>
/// <para>
/// An operation that changes something always has one entry, also when it failed after a change. A read-only one has an entry only when its
/// audit is required.
/// </para>
/// <para>
/// A job has one entry for its end. With required audit it has one for each attempt instead, because each attempt states its intention before
/// it starts; an attempt that waits or is given back then has that as its outcome. Only a lost worker leaves an entry without one.
/// </para>
/// <para><c>notes</c>: From <see cref="CallState.AuditNotes"/>. Stored after redaction as <c>{"notes": [...]}</c>, or as null when there are none.</para>
/// </remarks>
internal interface IAuditTrail
{
    /// <summary>
    /// For work with required audit: stores the entry without an outcome before anything happens. When the commit fails, the work must
    /// not run. An entry without an outcome after its time is shown as "outcome unknown".
    /// </summary>
    /// <remarks><c>key</c>: Of the request. The entry is then stored only if this call owns the key, so a repeated call leaves no
    /// second one. Add it to the unit of work that claims the key. The same entry can be stored twice without an error, because that unit of work
    /// is sent again after a lost answer.</remarks>
    void AddIntention(UnitOfWork work, AuditEntry entry, Pipeline.RequestKey? key = null);

    /// <summary>Completes an entry of <see cref="AddIntention"/> in the unit of work that ends the call.</summary>
    void AddOutcome(UnitOfWork work, Guid id, string outcome, IReadOnlyList<string> notes);

    /// <summary>For work without required audit: a complete entry in the unit of work that ends the call.</summary>
    void AddComplete(UnitOfWork work, AuditEntry entry, string outcome, IReadOnlyList<string> notes);
}

/// <summary>Who did what, and by which rule. IDs only, never names or addresses.</summary>
internal sealed record AuditEntry
{
    /// <summary>Made by the caller with <see cref="Guid.CreateVersion7()"/>.</summary>
    public required Guid Id { get; init; }

    public required string Environment { get; init; }

    /// <summary>Null for an action of staff that concerns no site.</summary>
    public required string? Site { get; init; }

    /// <summary><c>contact</c>, <c>visitor</c>, <c>system</c>, <c>schedule</c> or <c>staff</c>.</summary>
    public required string OriginatorKind { get; init; }

    public Guid? ContactId { get; init; }

    /// <summary>System, schedule or the object ID of staff. <c>command</c> for staff at the command line, whom nobody has asked for a name.</summary>
    public string? OriginatorName { get; init; }

    /// <summary>Such as <c>operation case.update</c>.</summary>
    public required string Work { get; init; }

    public RowReference? Record { get; init; }

    public string? Rule { get; init; }

    public IReadOnlyList<string> Roles { get; init; } = [];

    public required string Reference { get; init; }

    public Guid? JobId { get; init; }

    /// <summary>The entry says whether a job was accepted. How the job ended is another entry with the same work.</summary>
    public bool IsStart { get; init; }

    /// <summary>When an intention without an outcome counts as unknown: the time limit and 15 seconds.</summary>
    public TimeSpan Due { get; init; }

    /// <summary>The entry for a call whose access is decided, also when it was refused.</summary>
    public static AuditEntry For(CallState call) => new()
    {
        Id = Guid.CreateVersion7(),
        Environment = call.Site.Environment.Name,
        Site = call.Site.Name,
        OriginatorKind = call.Originator.Kind.ToString().ToLowerInvariant(),
        ContactId = call.Originator.ContactId,
        OriginatorName = call.Originator.Name,
        Work = call.Name,
        Record = call.About,
        Rule = call.Authorization.Rule,
        Roles = call.Authorization.Roles,
        Reference = call.Reference,
        JobId = call.Lease?.JobId,
        Due = (call.Definition?.TimeLimit ?? TimeSpan.Zero) + TimeSpan.FromSeconds(15),
    };

    /// <summary>The entry for a command of the service.</summary>
    public static AuditEntry ForCommand(string environment, string? site, string work) => new()
    {
        Id = Guid.CreateVersion7(),
        Environment = environment,
        Site = site,
        OriginatorKind = "staff",
        OriginatorName = "command",
        Work = work,
        Reference = Calls.Reference.New(),
    };
}

/// <summary>Values of the column <c>outcome</c>. The end of a job uses the name of its final state.</summary>
internal static class AuditOutcome
{
    public const string Succeeded = "succeeded";

    public const string Failed = "failed";

    public const string Denied = "denied";

    /// <summary>An attempt that ended because the job waits for input.</summary>
    public const string Waiting = "waiting";

    /// <summary>An attempt that was given back, for example at a shutdown. It does not count.</summary>
    public const string GivenBack = "given_back";

    /// <summary>An attempt that failed and is repeated.</summary>
    public const string AttemptFailed = "attempt_failed";
}
