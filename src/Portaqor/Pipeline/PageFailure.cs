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
        PortaqorException { Reason: var reason, DetailsJson: var details } when reason is not null || details is not null => Create(reason, details),
        PermanentJobException { Reason: var reason, DetailsJson: var details } when reason is not null || details is not null => Create(reason, details),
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
    public static byte[]? Write(object? details) =>
        details is null ? null : NullCharacters.Replace(JsonSerializer.SerializeToUtf8Bytes(details, details.GetType(), PortaqorJson.Plain));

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

    private static PageFailure Create(string? reason, byte[]? details) =>
        details?.Length > LargestDetails ? new(reason, null, true) : new(reason, details, false);
}
