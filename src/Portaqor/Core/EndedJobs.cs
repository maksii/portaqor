using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Portaqor.Calls;
using Portaqor.Definitions;

namespace Portaqor;

/// <summary>How a job ended.</summary>
public enum JobEnd
{
    /// <summary>The handler returned.</summary>
    Succeeded,

    /// <summary>The handler returned and named failed items.</summary>
    PartlySucceeded,

    /// <summary>An error without another attempt: the last attempt failed, its worker was lost, the time was over, or no input came in time.</summary>
    Failed,

    /// <summary>Somebody cancelled it, before, between or during its attempts.</summary>
    Cancelled,

    /// <summary>The originator has no access any more.</summary>
    Denied,
}

/// <summary>Why Portaqor asks a running handler to stop.</summary>
public enum JobStop
{
    /// <summary>It does not. The handler can go on.</summary>
    None,

    /// <summary>Somebody cancelled the job. It ends, so its prepared work can be undone.</summary>
    Cancelled,

    /// <summary>This instance stops or lost the job. The job goes on, here or on another one: undo nothing.</summary>
    GoesOn,

    /// <summary>The time limit of the attempt is over. The job runs again, unless this was its last attempt.</summary>
    TimeLimit,

    /// <summary>The originator has no access any more. The job ends.</summary>
    AccessLost,
}

/// <summary>The code that runs after each end of a job, from <c>OnEnded</c>.</summary>
public interface IJobEndHandler<in TInput>
{
    /// <summary>Does the work. It can run again after an interruption, so put each change into a step.</summary>
    Task EndedAsync(EndedJobContext context, TInput input, CancellationToken cancellationToken);
}

/// <summary>
/// Context of the work after the end of a job. It is a job of its own, with its own steps, attempts and place on the staff page.
/// </summary>
/// <remarks>
/// It works for the application and not for a contact, whose access can be gone: <see cref="PortaqorContext.Originator"/> is the system <c>ended</c>.
/// Use <see cref="PortaqorContext.AsApplication"/> for Dataverse.
/// </remarks>
public class EndedJobContext : WorkContext
{
    private readonly EndedJobInfo? _ended;

    /// <summary>For Portaqor and for tests.</summary>
    protected internal EndedJobContext() { }

    internal EndedJobContext(CallState call, EndedJobInfo ended) : base(call) => _ended = ended;

    private EndedJobInfo Ended => _ended ?? throw new NotSupportedException("A test must override this member.");

    /// <summary>ID of the job that has ended.</summary>
    public virtual Guid EndedJobId => Ended.Id;

    /// <summary>How it ended.</summary>
    public virtual JobEnd Outcome => Ended.Outcome;

    /// <summary>Why it did not succeed, as pages see it, such as <c>worker_lost</c>, <c>time_limit</c>, <c>input_deadline</c> or an error code. Else null.</summary>
    public virtual string? Code => Ended.Code;

    /// <summary>The <see cref="PermanentJobException.Reason"/> or <see cref="PortaqorException.Reason"/> that the handler gave. Else null.</summary>
    public virtual string? Reason => Ended.Reason;

    /// <summary>Who started it.</summary>
    public virtual Originator StartedBy => Ended.StartedBy;

    /// <summary>The result of a step that it had finished. False when it never came that far.</summary>
    /// <param name="name">Name of the step.</param>
    /// <param name="result">The stored result.</param>
    public virtual bool TryGetStep<TValue>(string name, [MaybeNullWhen(false)] out TValue result)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!Ended.Steps.TryGetValue(name, out var json))
        {
            result = default;
            return false;
        }

        result = JsonSerializer.Deserialize<TValue>(json ?? "null"u8, PortaqorJson.Plain)!;
        return true;
    }

    /// <summary>
    /// True when <c>StartOnceAsync</c> may have started this step, also when nobody knows whether the other system has done it. Look there before you
    /// undo it.
    /// </summary>
    /// <param name="name">Name of the step.</param>
    public virtual bool MayHaveStarted(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Ended.Steps.ContainsKey(Traverse.JobRun.StartedMark(name));
    }
}

/// <summary>Which ends the starting contact hears about, how they hear about them and what they learn.</summary>
public sealed record JobNoticeOptions
{
    /// <summary>A direct message of type <see cref="JobEnded"/>. Default <c>job.ended</c>. Register it first to set its lifetime.</summary>
    public string MessageName { get; init; } = JobEnded.MessageName;

    /// <summary>All jobs using this message name must agree on delivery. Default one active tab.</summary>
    public LiveDelivery Delivery { get; init; } = LiveDelivery.OneActiveTab;

    /// <summary>Send only for these outcomes. Null includes every end.</summary>
    public IReadOnlyList<JobEnd>? Outcomes { get; init; }

    /// <summary>Include the failure code when available. Default true.</summary>
    public bool IncludeCode { get; init; } = true;

    /// <summary>Include the reason when available. Default true.</summary>
    public bool IncludeReason { get; init; } = true;

    /// <summary>Include the record reference when available. Default true.</summary>
    public bool IncludeRecord { get; init; } = true;

    internal JobEnded Create(Guid id, string type, string state, string? code, string? reason, RowReference? record) =>
        new(id, type, state, IncludeCode ? code : null, IncludeReason ? reason : null, IncludeRecord ? record : null);
}

/// <summary>The message of <c>NotifyStarter</c>. It says that a job has ended and holds neither its input nor its result.</summary>
/// <param name="JobId">ID of the job.</param>
/// <param name="Type">Name of the job type.</param>
/// <param name="State">The final state, as in the job state of a page.</param>
/// <param name="Code">Why it did not succeed, or null.</param>
/// <param name="Reason">The reason that the handler gave, or null.</param>
/// <param name="Record">The record of the job, or null.</param>
public sealed record JobEnded(Guid JobId, string Type, string State, string? Code, string? Reason, RowReference? Record)
{
    internal const string MessageName = "job.ended";
}

/// <summary>What <see cref="EndedJobContext"/> shows.</summary>
internal sealed record EndedJobInfo(Guid Id, JobEnd Outcome, string? Code, string? Reason, Originator StartedBy, IReadOnlyDictionary<string, byte[]?> Steps);
