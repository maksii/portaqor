using System.Buffers;
using System.Text.Json;
using Portaqor.Definitions;
using Portaqor.Pipeline;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.Vestige;

namespace Portaqor.Traverse;

/// <summary>Why the engine stops a handler.</summary>
internal enum StopReason
{
    None,

    /// <summary>Somebody asked for it. The handler may still end its work in its own time.</summary>
    Cancelled,

    /// <summary>This instance stops. The same as above, with a shorter time.</summary>
    Shutdown,

    TimeLimit,

    /// <summary>The lease could not be renewed for too long.</summary>
    Lease,

    /// <summary>The job is not ours any more.</summary>
    Lost,

    /// <summary>The originator lost the access.</summary>
    Denied,

    /// <summary>For too long nobody could say whether the access still exists.</summary>
    AccessUnknown,
}

/// <summary>How an attempt ends. <see cref="JobAttempt"/> stores it.</summary>
internal abstract record AttemptEnd
{
    private AttemptEnd() { }

    /// <summary>For the timeline, the audit, logs and metrics.</summary>
    public abstract string Outcome { get; }

    /// <summary>For the log.</summary>
    public Exception? Error { get; init; }

    /// <summary>The final state of the job.</summary>
    internal sealed record Finished(string State, string? Code = null, byte[]? Result = null, byte[]? Detail = null, Action<UnitOfWork>? Finish = null) : AttemptEnd
    {
        public override string Outcome => State;
    }

    /// <summary>Counts as a failure, and is repeated unless it was the last attempt.</summary>
    internal sealed record Failed(string Code, byte[]? Detail, bool IsLast, Action<UnitOfWork>? Finish = null) : AttemptEnd
    {
        public override string Outcome => IsLast ? AuditOutcome.Failed : AuditOutcome.AttemptFailed;

        /// <summary>When the handler wants the next attempt. Null: after the delay of the job.</summary>
        public TimeSpan? RetryAfter { get; init; }
    }

    /// <summary>Goes back to the queue without a failure.</summary>
    internal sealed record GivenBack(string Reason, TimeSpan Delay) : AttemptEnd
    {
        public override string Outcome => AuditOutcome.GivenBack;
    }

    /// <summary>
    /// The handler waited for input, and that is stored already: the job waits, or it has ended because its cancellation was requested.
    /// </summary>
    internal sealed record Waits(bool Cancelled) : AttemptEnd
    {
        public override string Outcome => Cancelled ? "cancelled" : AuditOutcome.Waiting;
    }

    /// <summary>Somebody else has the job, so nothing may be stored.</summary>
    internal sealed record Lost : AttemptEnd
    {
        public override string Outcome => "lost";
    }

    /// <summary>
    /// One text as the detail of a timeline entry. Only <c>message</c>, the fields of <see cref="Refuse"/> and <c>failure</c> are ever shown on a page.
    /// </summary>
    public static byte[] Explain(string name, string text, IRedactor redactor, PageFailure? failure = null) =>
        Write(writer => writer.WriteString(name, redactor.Redact(text)), failure);

    /// <summary>The same with the refused fields, which the page can show beside its own.</summary>
    public static byte[] Refuse(string text, IReadOnlyDictionary<string, string[]> fields, IRedactor redactor, PageFailure? failure = null) => Write(writer =>
    {
        writer.WriteString("error"u8, redactor.Redact(text));
        writer.WritePropertyName("fields"u8);
        ErrorMapper.WriteFields(writer, fields, redactor.Redact);
    }, failure);

    private static byte[] Write(Action<Utf8JsonWriter> write, PageFailure? failure)
    {
        var detail = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(detail))
        {
            writer.WriteStartObject();
            write(writer);
            if (failure is not null)
            {
                writer.WriteStartObject("failure"u8);
                failure.WriteTo(writer);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return NullCharacters.Replace(detail.WrittenSpan.ToArray());
    }
}
