using System.Buffers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Portaqor.Pipeline;
using Portaqor.Scry;

namespace Portaqor.Rift;

/// <summary>
/// Reads the bodies of incoming calls into memory, because a signature is about the exact bytes. All bodies together have a limit, so many
/// callers at once cannot take the memory of the pages, see <see cref="BodyBudget"/>, which also says when an unproven body can push a genuine
/// one out. Singleton, safe for concurrent use.
/// </summary>
internal sealed class HookBodies(long most = 128L * 1024 * 1024)
{
    /// <summary>One caller whose signature covers the body can hold a quarter before anything is proven.</summary>
    private const int CallerShares = 4;

    private readonly BodyBudget _budget = new(most);

    /// <summary>
    /// Refuses with <see cref="ErrorCode.TooLarge"/> as soon as more than the limit arrives, also when the length in the header was wrong or missing, and throws
    /// <see cref="ErrorCode.Unavailable"/> when too many bodies are held already.
    /// </summary>
    /// <remarks>
    /// <c>stranger</c>: Who sends, when only the body can prove it. Null when the credential was checked already.<br/>
    /// <c>use</c>: The bytes count until it ends, and are gone after it.
    /// </remarks>
    public async Task<T> UseAsync<T>(
        HttpRequest request, int limit, (string Caller, string Network)? stranger, Func<ReadOnlyMemory<byte>, Task<T>> use, CancellationToken cancellationToken)
    {
        // The server's own limit is for pages, and a caller can have a higher one.
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } server) server.MaxRequestBodySize = limit + 1L;
        using var share = _budget.Open(stranger?.Caller, CallerShares, stranger?.Network, limit);
        byte[] buffer;
        int length;
        try
        {
            (buffer, length) = await share.ReadAsync(StoppableBody.Of(request), limit, () => TooLarge(limit), _ => Full(), GivenUp, cancellationToken);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            throw TooLarge(limit);
        }

        try
        {
            return await use(buffer.AsMemory(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static HookRefusedException TooLarge(int limit) =>
        new(RefusalReason.Size, new PortaqorException(ErrorCode.TooLarge, $"The body has more than {limit / 1024} KB. The limit is BodyKb."));

    // Nothing has proven who sent this body. Staff see it all the same, or a genuine delivery would be lost unnoticed.
    private static HookRefusedException GivenUp() =>
        new(RefusalReason.NoRoom, new PortaqorException(ErrorCode.Unavailable, "The room of this unproven body went to other bodies."));

    private static HookRefusedException Full() =>
        new(RefusalReason.Limit, new PortaqorException(ErrorCode.Unavailable, "Too many bodies of incoming calls are in memory."));
}
