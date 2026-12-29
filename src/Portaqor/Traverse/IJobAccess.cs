using System.Text.Json;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>Which of the own jobs a contact asks for. Null and false do not limit the list.</summary>
internal readonly record struct JobFilter(string? Type, RowReference? Record, bool IsUnfinished);

internal enum JobAction
{
    Watch,
    Cancel,

    /// <summary>With the name of the input.</summary>
    Input,
}

/// <summary>Who may see and change a job. Singleton, safe for concurrent use.</summary>
internal interface IJobAccess
{
    /// <summary>
    /// Finds the job and decides. A job that does not exist, belongs to a site that does not share it, or is not allowed throws the same
    /// <see cref="ErrorCode.Denied"/>. The rules are evaluated on the job's own site; on another site only ownership counts.
    /// </summary>
    /// <remarks>
    /// <c>call</c>: Who asks. A visitor is known by <see cref="CallStart.VisitorKeyHash"/>.<br/>
    /// <c>input</c>: For <see cref="JobAction.Input"/>. A name that is not registered throws <see
    /// cref="ErrorCode.Invalid"/>.<br/>
    /// <c>maxAge</c>: How old facts may be.
    /// </remarks>
    Task<JobView> FindAsync(CallState call, Guid jobId, JobAction action, string? input, TimeSpan maxAge, CancellationToken cancellationToken);

    /// <summary>
    /// The unfinished job of the site of the call that has this key of <c>OneAtATime</c>, or null. Its ID may leave Portaqor only when
    /// <c>MayReuse</c> is true, after the watch rule and the duplicate start policy both pass.
    /// </summary>
    Task<(Guid Id, bool MayReuse)?> FindSingleAsync(CallState call, JobStart start, Portaqor.Files.StoredFile? file, TimeSpan maxAge, CancellationToken cancellationToken);

    /// <summary>
    /// The same for the topics of a stream, with as few queries as possible. Never throws for a refusal or an outage.
    /// </summary>
    /// <returns>One answer for each job, in the same order.</returns>
    Task<IReadOnlyList<(Threshold.ScopeAnswer Answer, SiteRuntime? Site)>> DecideManyAsync(
        CallState call, IReadOnlyList<Guid> jobIds, TimeSpan maxAge, CancellationToken cancellationToken);
}

/// <summary>A job as it is stored.</summary>
/// <remarks>Only a page read or list includes <c>Wire</c> with <c>id, type, record, state, version, percent, step, data, result,
/// failures, waitingFor, deadline, code, message, reference</c>.</remarks>
internal sealed record JobView(Guid Id, string Type, string State, SiteRuntime Site, Originator Originator, bool IsFinished, JsonElement Wire)
{
    /// <summary>The row the job is about.</summary>
    public RowReference? Record { get; init; }

    /// <summary>The job has said that it is too late. A cancellation is then a conflict.</summary>
    public bool IsTooLateToCancel { get; init; }

    /// <summary>Whether the caller may cancel it now. Null when nobody has asked, or when nobody knows.</summary>
    public bool? CanCancel { get; init; }

    /// <summary>The rule that allowed it, for the audit.</summary>
    public string? Rule { get; init; }
}

/// <summary>
/// What staff can do with jobs. Singleton. The caller checks the role and writes the audit in the given unit of work, so the action and its
/// entry are stored together. When the state does not allow an action, the commit throws <see cref="ErrorCode.Conflict"/>.
/// </summary>
/// <remarks><c>by</c>: From <see cref="OriginatorText.WithoutPerson"/>, or <c>staff:{object ID}</c>, or <c>erase</c>. Never the ID of a contact,
/// because the erasure of a contact does not look there.</remarks>
internal interface IJobControl
{
    /// <summary>
    /// Ends a waiting job at once and asks a running one to stop. Also for pages, after <see cref="IJobAccess.FindAsync"/>. A job
    /// that has ended is a conflict, and so is one that called <see cref="JobContext.DisallowCancelAsync"/>.
    /// </summary>
    /// <remarks><c>evenIfTooLate</c>: Only for the erasure of a contact.</remarks>
    void Cancel(UnitOfWork work, Guid jobId, string by, bool evenIfTooLate = false);

    /// <summary>Starts a failed job again with the original originator and input. Every other state is a conflict.</summary>
    void Retry(UnitOfWork work, Guid jobId, string by);

    /// <summary>Lets one unfinished job run although the service is paused. A job that is released or has ended is a conflict.</summary>
    void Release(UnitOfWork work, Guid jobId, string by);

    /// <summary>Checks the original contact and starts a separate job with fresh steps and a new reference.</summary>
    Task<Guid> ResubmitAsync(UnitOfWork work, Guid jobId, long revision, string by, CancellationToken cancellationToken);

    /// <summary>Before <see cref="RunSchedule"/>: finds the unfinished jobs of an instance without <c>OneAtATime</c>, which the run must not overlap.</summary>
    Task PrepareScheduleAsync(string schedule, CancellationToken cancellationToken);

    /// <summary>
    /// Runs a schedule now. An unknown name throws <see cref="ErrorCode.Invalid"/>, and an unfinished job of the same schedule is a conflict.
    /// A snapshot from the staff page must still match. Returns the ID of the job, which exists after the commit.
    /// </summary>
    Guid RunSchedule(UnitOfWork work, string schedule, string? snapshot = null);
}
