using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Pipeline;

/// <summary>What a page learns about a failure.</summary>
/// <remarks>
/// <c>Fields</c>: Messages by field of the input or name of a header.<br/>
/// <c>RetryAfter</c>: Null when the same request must not be sent again, or when nothing is known about it.<br/>
/// <c>Failure</c>: What the handler adds for the page.<br/>
/// <c>Title</c>: In place of the usual one, from <see cref="PageRoute.Hint"/>.
/// </remarks>
internal sealed record PageError(ErrorCode Code, IReadOnlyDictionary<string, string[]>? Fields = null, TimeSpan? RetryAfter = null, PageFailure? Failure = null, string? Title = null)
{
    public static PageError Invalid(string field, string message) => new(ErrorCode.Invalid, new Dictionary<string, string[]> { [field] = [message] });
}

/// <summary>
/// The only place that turns a failure into an answer. It uses the code and the messages that are meant for pages. The text of an exception
/// can contain names of tables, addresses or data, so it never gets here.
/// </summary>
internal static class ErrorMapper
{
    internal static readonly TimeSpan UsualPause = TimeSpan.FromSeconds(5);

    private const int MostFields = 50;
    internal const int MostMessages = 10;
    private const int LongestMessage = 500;

    /// <param name="exception">What ended the call.</param>
    /// <param name="mayRepeat">The same request can be sent again, because nothing can have happened yet.</param>
    /// <param name="disclosure">The fields and failure data allowed by the registration.</param>
    public static PageError Map(Exception exception, bool mayRepeat, FailureDisclosure disclosure = FailureDisclosure.Full)
    {
        switch (exception)
        {
            case PortaqorException { Code: ErrorCode.Limited } limited:
                return new(ErrorCode.Limited, RetryAfter: limited.RetryAfter ?? UsualPause, Failure: PageFailure.Of(limited, disclosure));
            case PortaqorException { Code: ErrorCode.Unavailable } unavailable:
                return new(ErrorCode.Unavailable, RetryAfter: mayRepeat && !unavailable.NeedsNewInput ? unavailable.RetryAfter ?? UsualPause : null, Failure: PageFailure.Of(unavailable, disclosure));
            case PortaqorException known:
                return new(known.Code, disclosure == FailureDisclosure.Full ? known.Fields : null, known.RetryAfter, PageFailure.Of(known, disclosure));
            case BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge }:
                return new(ErrorCode.TooLarge);
            case BadHttpRequestException:
                return new(ErrorCode.Invalid);
            case CommitUnknownException:
                return new(ErrorCode.OutcomeUnknown);
            default:
                // A database of the consumer uses the same driver, and its outage is one too.
                return DatabaseErrors.TryTranslate(exception, out var translated) && translated is PortaqorException { Code: ErrorCode.Unavailable }
                    ? Map(translated, mayRepeat, disclosure)
                    : new(ErrorCode.Failed);
        }
    }

    /// <summary>Writes RFC 9457 problem details. The headers of <see cref="PageHeaders"/> are already set.</summary>
    public static Task WriteAsync(HttpResponse response, PageError error, string reference, CancellationToken cancellationToken)
    {
        var (status, code, title) = ErrorCodes.Describe(error.Code);
        // What the sender still sends of a refused body is read away for the few seconds that the web server gives it, and kept nowhere. Above its
        // own limit of 30,000,000 bytes it would close at once instead, and a proxy that is still sending then answers 502 in place of this. The
        // limit can only be changed while nothing of the body has been read.
        if (response.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = null;
        if (error.RetryAfter is { } pause)
            response.Headers.RetryAfter = Math.Max(1, (long)Math.Ceiling(pause.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return WriteAsync(response, status, code, error.Title ?? title, reference, error.Fields, "application/problem+json", cancellationToken, error.Failure);
    }

    /// <summary>
    /// Success, but the result is not kept. It has exactly the members of a problem, because that is how the client tells it from the result
    /// of an operation.
    /// </summary>
    public static Task WriteAlreadyDoneAsync(HttpResponse response, string reference, CancellationToken cancellationToken) =>
        WriteAsync(response, StatusCodes.Status200OK, ErrorCodes.AlreadyDone, "OK", reference, null, "application/json", cancellationToken);

    private static async Task WriteAsync(
        HttpResponse response, int status, string code, string title, string reference, IReadOnlyDictionary<string, string[]>? fields, string contentType,
        CancellationToken cancellationToken, PageFailure? failure = null)
    {
        var body = Compose(status, code, title, reference, fields, failure);
        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength = body.Length;
        await response.Body.WriteAsync(body, cancellationToken);
    }

    /// <summary>The names of fields and the messages can repeat what the sender sent, so their length and their number have a bound here.</summary>
    public static ReadOnlyMemory<byte> Compose(int status, string code, string title, string reference, IReadOnlyDictionary<string, string[]>? fields, PageFailure? failure = null)
    {
        if (status is not (>= 400 and < 500)) failure = null;
        var body = new ArrayBufferWriter<byte>(256 + (failure?.Details?.Length ?? 0) + 64 * Math.Min(fields?.Count ?? 0, MostFields));
        using (var writer = new Utf8JsonWriter(body))
        {
            writer.WriteStartObject();
            writer.WriteString("type"u8, "about:blank"u8);
            writer.WriteString("title"u8, title);
            writer.WriteNumber("status"u8, status);
            writer.WriteString("code"u8, code);
            writer.WriteString("reference"u8, reference);
            if (fields is { Count: > 0 })
            {
                writer.WritePropertyName("errors"u8);
                WriteFields(writer, fields, static text => text);
            }

            failure?.WriteTo(writer);
            writer.WriteEndObject();
        }

        return body.WrittenMemory;
    }

    /// <summary>An object with the messages of each field. The page gets the same for a call and for a job.</summary>
    /// <param name="writer">Where the value goes.</param>
    /// <param name="fields">The refused fields.</param>
    /// <param name="change">What happens to each name and message before it is cut.</param>
    public static void WriteFields(Utf8JsonWriter writer, IReadOnlyDictionary<string, string[]> fields, Func<string, string> change)
    {
        writer.WriteStartObject();
        var written = 0;
        foreach (var (field, messages) in fields)
        {
            writer.WriteStartArray(Cut(change(field), InputContract.LongestName));
            foreach (var message in messages.AsSpan(0, Math.Min(messages.Length, MostMessages))) writer.WriteStringValue(Cut(change(message), LongestMessage));
            writer.WriteEndArray();
            if (++written == MostFields) break;
        }

        writer.WriteEndObject();
    }

    /// <summary>At most <paramref name="most"/> characters of a text, and a sign that there was more.</summary>
    public static string Cut(string text, int most) =>
        text.Length <= most ? text : $"{text.AsSpan(0, char.IsHighSurrogate(text[most - 1]) ? most - 1 : most)}…";
}
