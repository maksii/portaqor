using System.Text.Json;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Pipeline;

/// <summary>What a handler tells a page about its failure besides the code: a reason to decide by, and data for the texts of the page.</summary>
/// <param name="Reason">Chosen by the handler, such as <c>lines_closed</c>.</param>
/// <param name="Details">JSON, or null.</param>
/// <param name="DetailsOmitted">The handler gave more than <see cref="LargestDetails"/>.</param>
internal sealed record PageFailure(string? Reason, byte[]? Details, bool DetailsOmitted)
{
    public const int LargestDetails = 4096;
    private const int LongestReason = 100;

    /// <summary>Null when the exception names neither.</summary>
    public static PageFailure? Of(Exception? exception) => exception switch
    {
        PortaqorException { Reason: var reason, Details: var value, DetailsJson: var json } when reason is not null || value is not null =>
            new(reason, json, value is not null && json is null),
        PermanentJobException { Reason: var reason, Details: var value, DetailsJson: var json } when reason is not null || value is not null =>
            new(reason, json, value is not null && json is null),
        _ => null,
    };

    public static PageFailure? Of(Exception? error, FailureDisclosure disclosure) => disclosure switch
    {
        FailureDisclosure.Full => Of(error),
        FailureDisclosure.ReasonOnly when error is PortaqorException { Reason: { } reason } => new(reason, null, false),
        FailureDisclosure.ReasonOnly when error is PermanentJobException { Reason: { } reason } => new(reason, null, false),
        _ => null,
    };

    /// <summary>A page compares it, so it is no text: letters, digits and <c>_ - .</c> only.</summary>
    public static string? CheckReason(string? reason)
    {
        if (reason is null) return null;
        if (reason.Length is 0 or > LongestReason || !reason.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '_' or '-' or '.'))
            throw new ArgumentException($"A reason has 1 to {LongestReason} letters, digits or the characters _ - and a dot, such as lines_closed.", nameof(reason));
        return reason;
    }

    /// <summary>Written where the exception is made: the object can change afterwards, and what is no JSON shows its mistake there.</summary>
    public static byte[]? SerializeDetails(object? details)
    {
        // Even before escaping, a string needs its quotes and binary data needs Base64.
        if (details is null or string { Length: > LargestDetails - 2 } or byte[] { Length: > (LargestDetails - 2) / 4 * 3 }) return null;
        using var buffer = new DetailsBuffer();
        JsonSerializer.Serialize(buffer, details, details.GetType(), PortaqorJson.Plain);
        return buffer.Omitted ? null : NullCharacters.Replace(buffer.GetBuffer());
    }

    /// <summary>The members <c>reason</c>, <c>details</c> and <c>detailsOmitted</c>, as far as they exist.</summary>
    public void WriteTo(Utf8JsonWriter writer)
    {
        if (Reason is not null) writer.WriteString("reason"u8, Reason);
        if (Details is not null)
        {
            writer.WritePropertyName("details"u8);
            writer.WriteRawValue(Details, skipInputValidation: true);
        }

        if (DetailsOmitted) writer.WriteBoolean("detailsOmitted"u8, true);
    }

    // Finish serialization to catch invalid data, but do not collect a large object in a second copy.
    private sealed class DetailsBuffer : MemoryStream
    {
        public bool Omitted { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Keep(count)) base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Keep(buffer.Length)) base.Write(buffer);
        }

        private bool Keep(int count)
        {
            if (Length + count > LargestDetails) Omitted = true;
            if (Omitted) return false;
            // Small answers arrive in one write. Keep exactly their bytes and return that array directly.
            Capacity = (int)Length + count;
            return true;
        }
    }
}
