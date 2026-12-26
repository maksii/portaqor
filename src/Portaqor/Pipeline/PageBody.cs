using System.Buffers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Portaqor.Calls;
using Portaqor.Definitions;

namespace Portaqor.Pipeline;

/// <summary>
/// The body of one page call: JSON, or the part <c>input</c> with JSON and then the part <c>file</c>. Nothing is read before it is asked for,
/// and a file is never held in memory.
/// </summary>
internal sealed class PageBody
{
    /// <summary>For borders and headers of the two parts.</summary>
    private const int Overhead = 32_768;

    /// <summary>One contact can hold a sixteenth of the budget of all page bodies.</summary>
    private const int ContactShares = 16;

    private readonly HttpRequest _request;
    private readonly int _limit;
    private readonly BodyBudget _bodies;
    private readonly TimeSpan _deadline;
    private readonly TimeProvider _time;
    private readonly StoppableBody _body;
    private MultipartReader? _parts;

    private PageBody(HttpRequest request, int limit, string? boundary, BodyBudget bodies, TimeSpan deadline, TimeProvider time)
    {
        _request = request;
        _limit = limit;
        (_bodies, _deadline, _time) = (bodies, deadline, time);
        _body = StoppableBody.Of(request);
        if (boundary is not null) _parts = new MultipartReader(boundary, _body) { HeadersCountLimit = 16, HeadersLengthLimit = 8192 };
    }

    /// <summary>
    /// Looks at the headers only. Throws <see cref="ErrorCode.WrongType"/> and <see cref="ErrorCode.TooLarge"/>, and tells the server where to
    /// stop, because a body can come without a length.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="limit">Bytes of the JSON.</param>
    /// <param name="file">Null when the route takes no file.</param>
    /// <param name="bodies">The budget of all page bodies.</param>
    /// <param name="deadline">Time for the JSON to arrive.</param>
    /// <param name="time">Its clock.</param>
    public static PageBody Of(HttpRequest request, int limit, FileRule? file, BodyBudget bodies, TimeSpan deadline, TimeProvider time)
    {
        var type = ContentType(request) ?? throw new PortaqorException(ErrorCode.WrongType, "The body is neither JSON nor multipart.");
        var boundary = type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) ? Boundary(type) : null;
        // A registration with a file always gets both parts, so a missing file is noticed when it is asked for.
        if (boundary is not null && file is null) throw new PortaqorException(ErrorCode.WrongType, "This call takes no file.");
        var most = boundary is null ? limit : limit + file!.MaxBytes + Overhead;
        if (request.ContentLength > most) throw new PortaqorException(ErrorCode.TooLarge, $"The body has {request.ContentLength} bytes, and {most} are allowed.");
        // Only the outer fence. Both parts are counted exactly while they are read, and the server also counts the borders of chunks.
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = most + (most / 64) + Overhead;
        return new PageBody(request, limit, boundary, bodies, deadline, time);
    }

    /// <summary>The sender left the service waiting for the body, or broke it off.</summary>
    public bool IsUnsent => _body.IsUnsent;

    /// <summary>True for a type that some route takes. The parameters are checked too.</summary>
    public static bool IsKnownType(HttpRequest request) => ContentType(request) is not null;

    /// <summary>
    /// Reads the JSON and binds it. It throws <see cref="ErrorCode.Unavailable"/> when the body does not arrive in time or too many bytes are
    /// held, and <see cref="ErrorCode.Limited"/> when this sender holds its share of them.
    /// </summary>
    public async Task<object> ReadAsync(CallState call, InputContract contract, CancellationToken cancellationToken)
    {
        var contact = call.Originator.ContactId;
        using var share = _bodies.Open(
            contact is { } id ? (call.Site.Environment.Name, id) : null, ContactShares, contact is null ? PublicCalls.Network(call.ClientAddress) : null, _limit);
        using var end = new CancellationTokenSource(_deadline, _time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(end.Token, cancellationToken);
        byte[] buffer;
        int length;
        try
        {
            (buffer, length) = await ReadJsonAsync(share, limit.Token);
        }
        catch (OperationCanceledException exception) when (end.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PortaqorException(ErrorCode.Unavailable, "The body did not arrive in time.", exception);
        }

        try
        {
            return call.Input = contract.Read(buffer.AsMemory(0, length), call.Services);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// The file, to be read once. Ask for it only after the input was read and the call is allowed. At its end the stream makes sure that nothing
    /// follows.
    /// </summary>
    public async Task<PageFile> OpenFileAsync(CancellationToken cancellationToken)
    {
        var parts = _parts;
        _parts = null;
        if (parts is null || await NextAsync(parts, cancellationToken) is not { } part || Disposition(part) is not { } disposition
            || !HeaderUtilities.RemoveQuotes(disposition.Name).Equals("file", StringComparison.Ordinal))
            throw PortaqorException.InvalidField("file", "Send the file in the part 'file' after the part 'input'.");
        var name = HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).ToString();
        if (name.Length == 0) throw PortaqorException.InvalidField("file", "The file has no name.");
        return new PageFile(name, part.ContentType, new LastPart(part.Body, token => NextAsync(parts, token)));
    }

    private static MediaTypeHeaderValue? ContentType(HttpRequest request) =>
        MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
            && (IsJson(type) || (type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) && Boundary(type) is not null))
            ? type
            : null;

    private static bool IsJson(MediaTypeHeaderValue type)
    {
        if (!type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var parameter in type.Parameters)
        {
            if (!parameter.Name.Equals("charset", StringComparison.OrdinalIgnoreCase) || !HeaderUtilities.RemoveQuotes(type.Charset).Equals("utf-8", StringComparison.OrdinalIgnoreCase)) return false;
        }

        return true;
    }

    /// <summary>At most 70 characters, as RFC 2046 says.</summary>
    private static string? Boundary(MediaTypeHeaderValue type) => HeaderUtilities.RemoveQuotes(type.Boundary) is { Length: >= 1 and <= 70 } boundary ? boundary.ToString() : null;

    private static async Task<MultipartSection?> NextAsync(MultipartReader parts, CancellationToken cancellationToken)
    {
        try
        {
            var part = await parts.ReadNextSectionAsync(cancellationToken);
            // Browsers never send it, and nobody would decode it.
            return part?.Headers?.ContainsKey("Content-Transfer-Encoding") == true ? throw new PortaqorException(ErrorCode.Invalid, "A part has a transfer encoding.") : part;
        }
        catch (Exception exception) when (exception is InvalidDataException || (exception is IOException and not BadHttpRequestException && !cancellationToken.IsCancellationRequested))
        {
            throw new PortaqorException(ErrorCode.Invalid, "The parts of the body cannot be read.", exception);
        }
    }

    private static ContentDispositionHeaderValue? Disposition(MultipartSection part) =>
        ContentDispositionHeaderValue.TryParse(part.ContentDisposition, out var disposition) && disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase)
            ? disposition
            : null;

    private async Task<(byte[] Buffer, int Length)> ReadJsonAsync(BodyBudget.Share share, CancellationToken cancellationToken)
    {
        Stream source = _body;
        if (_parts is not null)
        {
            var part = await NextAsync(_parts, cancellationToken);
            if (part is null || Disposition(part) is not { } disposition || !HeaderUtilities.RemoveQuotes(disposition.Name).Equals("input", StringComparison.Ordinal))
                throw PortaqorException.InvalidField("input", "Send the part 'input' first.");
            if (!MediaTypeHeaderValue.TryParse(part.ContentType, out var type) || !IsJson(type)) throw new PortaqorException(ErrorCode.WrongType, "The part 'input' is not JSON.");
            source = part.Body;
        }

        try
        {
            return await share.ReadAsync(
                source, _limit, () => new PortaqorException(ErrorCode.TooLarge, $"The JSON has more than {_limit} bytes."),
                isFull => isFull
                    ? new PortaqorException(ErrorCode.Unavailable, "Too many request bodies are in memory.")
                    : new PortaqorException(ErrorCode.Limited, "Too many request bodies of this sender are in memory."),
                () => new PortaqorException(ErrorCode.Unavailable, "The room of this unproven body went to other bodies."),
                cancellationToken);
        }
        catch (IOException exception) when (exception is not BadHttpRequestException && !cancellationToken.IsCancellationRequested && _parts is not null)
        {
            throw new PortaqorException(ErrorCode.Invalid, "The parts of the body cannot be read.", exception);
        }
    }

    /// <summary>
    /// Reads the last part. Its end counts only when the body ends too: with another part behind the file the reader gets an error instead of
    /// the end, so an upload never completes.
    /// </summary>
    private sealed class LastPart(Stream part, Func<CancellationToken, Task<MultipartSection?>> next) : Stream
    {
        private bool _ended;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_ended || buffer.Length == 0) return 0;
            int read;
            try
            {
                read = await part.ReadAsync(buffer, cancellationToken);
            }
            catch (IOException exception) when (exception is not BadHttpRequestException && !cancellationToken.IsCancellationRequested)
            {
                throw new PortaqorException(ErrorCode.Invalid, "The file breaks off.", exception);
            }

            if (read > 0) return read;
            if (await next(cancellationToken) is not null) throw PortaqorException.InvalidField("file", "Send one file, and nothing after it.");
            _ended = true;
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        // The server allows no blocking reads.
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Read the file asynchronously.");

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>The file part of a request. Name and type come from the page and are not checked yet.</summary>
internal sealed record PageFile(string Name, string? ContentType, Stream Content);
