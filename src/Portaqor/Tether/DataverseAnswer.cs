using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Portaqor.Tether;

/// <summary>
/// The answer to one request or to one part of a batch. The bytes are in a rented buffer, so nothing of <see cref="Json"/> may be used after
/// the answer is disposed.
/// </summary>
internal sealed class DataverseAnswer : IDisposable
{
    private const int LargestAnswer = 256 * 1024 * 1024;

    private readonly ReadOnlyMemory<byte> _body;
    private byte[]? _rented;
    private JsonDocument? _document;

    private DataverseAnswer(HttpStatusCode status, ReadOnlyMemory<byte> body)
    {
        Status = status;
        _body = body;
    }

    public HttpStatusCode Status { get; }

    /// <summary>Null when the answer has no JSON.</summary>
    public JsonElement? Json => _document?.RootElement;

    /// <summary>The address of the written row.</summary>
    public string? EntityId { get; private init; }

    public TimeSpan? RetryAfter { get; private init; }

    /// <summary>The answers to the parts of a batch, in order.</summary>
    public IReadOnlyList<DataverseAnswer> Parts { get; private set; } = [];

    /// <summary>The content was JSON or a batch, but it is incomplete or broken.</summary>
    public bool IsBroken { get; private set; }

    /// <summary>What went wrong with a request that is no batch, or null.</summary>
    public DataverseProblem? Problem => DataverseProblem.Read(Status, Json) is { } problem ? problem with { RetryAfter = RetryAfter }
        : IsBroken ? DataverseProblem.NoAnswer(null)
        : null;

    /// <summary>What went wrong with this answer to <paramref name="request"/>, or null. A part of a batch whose number is wrong fails all.</summary>
    public DataverseProblem? ProblemOf(DataverseRequest request)
    {
        if (request.Parts.Count == 0 || Parts.Count == 0) return Problem ?? (request.Parts.Count == 0 ? null : DataverseProblem.NoAnswer(null));
        // Parts before the failed one can have written something.
        if (!request.ContinuesOnError && Parts.Select(part => part.Problem).FirstOrDefault(problem => problem is not null) is { } failed)
            return failed with { NothingDone = failed.NothingDone && request.Effect is null };
        return IsBroken || Parts.Count != request.Parts.Count ? DataverseProblem.NoAnswer(null) : null;
    }

    /// <summary>Reads the whole answer.</summary>
    public static async Task<DataverseAnswer> ReadAsync(HttpResponseMessage response, TimeProvider time, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        // The announced length is a hint up to 1 MB. A longer answer gets its memory as it arrives.
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Clamp(response.Content.Headers.ContentLength + 1 ?? 0, 16 * 1024, 1024 * 1024));
        var length = 0;
        try
        {
            // The buffer must be larger than the answer, or the end would not be seen.
            while (await stream.ReadAsync(buffer.AsMemory(length), cancellationToken) is > 0 and var read)
            {
                length += read;
                if (length < buffer.Length) continue;
                if (length >= LargestAnswer) throw new PortaqorException(ErrorCode.Failed, "An answer of Dataverse is larger than 256 MB.");
                var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                buffer.AsSpan(0, length).CopyTo(larger);
                ArrayPool<byte>.Shared.Return(buffer);
                buffer = larger;
            }

            var answer = new DataverseAnswer(response.StatusCode, buffer.AsMemory(0, length))
            {
                _rented = buffer,
                EntityId = response.Headers.TryGetValues("OData-EntityId", out var ids) ? ids.FirstOrDefault() : null,
                RetryAfter = Wait(response.Headers.RetryAfter, time),
            };
            answer.Parse(response.Content.Headers.ContentType, time);
            return answer;
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var part in Parts) part.Dispose();
        _document?.Dispose();
        _document = null;
        if (Interlocked.Exchange(ref _rented, null) is { } buffer) ArrayPool<byte>.Shared.Return(buffer);
    }

    private static TimeSpan? Wait(RetryConditionHeaderValue? header, TimeProvider time)
    {
        var wait = header?.Delta ?? (header?.Date is { } date ? date - time.GetUtcNow() : null);
        return wait is { } value ? TimeSpan.FromTicks(Math.Clamp(value.Ticks, 0, TimeSpan.TicksPerHour)) : null;
    }

    private void Parse(MediaTypeHeaderValue? type, TimeProvider time)
    {
        if (_body.IsEmpty) return;
        switch (type?.MediaType)
        {
            case "application/json":
                try
                {
                    _document = JsonDocument.Parse(_body);
                }
                catch (JsonException)
                {
                    IsBroken = true;
                }

                break;
            case "multipart/mixed" when type.Parameters.FirstOrDefault(parameter => parameter.Name.Equals("boundary", StringComparison.OrdinalIgnoreCase))?.Value is { } boundary:
                (Parts, IsBroken) = Split(Encoding.ASCII.GetBytes($"--{boundary.Trim('"')}"), time);
                break;
        }
    }

    private (List<DataverseAnswer> Parts, bool IsBroken) Split(ReadOnlySpan<byte> boundary, TimeProvider time)
    {
        var parts = new List<DataverseAnswer>();
        var at = _body.Span.IndexOf(boundary);
        while (at >= 0)
        {
            at += boundary.Length;
            // The last boundary ends with two hyphens. Without it the answer was cut.
            if (_body.Span[at..].StartsWith("--"u8)) return (parts, false);
            var length = _body.Span[at..].IndexOf(boundary);
            if (length < 0 || ReadPart(_body.Slice(at, length), time) is not { } part) break;
            parts.Add(part);
            at += length;
        }

        return (parts, true);
    }

    /// <summary>A part has headers of its own, then a complete HTTP answer.</summary>
    private static DataverseAnswer? ReadPart(ReadOnlyMemory<byte> part, TimeProvider time)
    {
        var start = part.Span.IndexOf("HTTP/1.1 "u8);
        if (start < 0) return null;
        var answer = part[(start + "HTTP/1.1 ".Length)..];
        var end = answer.Span.IndexOf("\r\n\r\n"u8);
        if (end < 0 || end < 3 || !int.TryParse(answer.Span[..3], NumberStyles.None, CultureInfo.InvariantCulture, out var status)) return null;
        var (entityId, retryAfter, contentType) = Headers(answer.Span[..end]);
        var result = new DataverseAnswer((HttpStatusCode)status, answer[(end + 4)..].TrimEnd("\r\n"u8))
        {
            EntityId = entityId,
            RetryAfter = RetryConditionHeaderValue.TryParse(retryAfter, out var retry) ? Wait(retry, time) : null,
        };
        result.Parse(!result._body.IsEmpty && MediaTypeHeaderValue.TryParse(contentType, out var parsed) ? parsed : null, time);
        return result;
    }

    /// <summary>Decode only the first value of each header we use. The first line is the HTTP status.</summary>
    private static (string? EntityId, string? RetryAfter, string? ContentType) Headers(ReadOnlySpan<byte> headers)
    {
        string? entityId = null, retryAfter = null, contentType = null;
        foreach (var range in headers.Split("\r\n"u8))
        {
            if (range.Start.Value == 0) continue;
            var line = headers[range];
            var end = line.IndexOf((byte)':');
            if (end < 0) continue;
            var name = line[..end];
            var value = line[(end + 1)..];
            if (Ascii.EqualsIgnoreCase(name, "OData-EntityId"u8)) entityId ??= Encoding.UTF8.GetString(value).Trim();
            else if (Ascii.EqualsIgnoreCase(name, "Retry-After"u8)) retryAfter ??= Encoding.UTF8.GetString(value).Trim();
            else if (Ascii.EqualsIgnoreCase(name, "Content-Type"u8)) contentType ??= Encoding.UTF8.GetString(value).Trim();
        }

        return (entityId, retryAfter, contentType);
    }
}
