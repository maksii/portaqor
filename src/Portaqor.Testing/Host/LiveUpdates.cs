using System.Net.ServerSentEvents;
using System.Text.Json;

namespace Portaqor.Testing;

/// <summary>One event of the host.</summary>
/// <param name="Name">Such as <c>changed</c>, <c>job</c>, <c>state</c>, <c>presence</c> or <c>message</c>.</param>
/// <param name="Data">Its members.</param>
public sealed record LiveEvent(string Name, JsonElement Data);

/// <summary>An open live stream of a page. It reads only while a test asks for the next event.</summary>
public sealed class LiveUpdates : IAsyncDisposable
{
    private readonly TimeSpan _timeout;

    private readonly HttpResponseMessage _response;
    private readonly CancellationTokenSource _close = new();
    private readonly IAsyncEnumerator<SseItem<string>> _events;

    private LiveUpdates(HttpResponseMessage response, Stream body, TimeSpan timeout)
    {
        _timeout = timeout;
        _response = response;
        _events = SseParser.Create(body).EnumerateAsync(_close.Token).GetAsyncEnumerator(_close.Token);
    }

    private Func<Guid, object?, CancellationToken, Task>? _setPresence;
    private Guid? _page;

    /// <summary>The contact may not follow the scope or job. Such a stream stays open and gets no events of it.</summary>
    public bool IsRefused { get; private set; }

    /// <summary>The next event with a name. Events before it with other names are skipped.</summary>
    /// <exception cref="PortaqorTestException">The host closed the stream, or the configured event timeout passed.</exception>
    /// <exception cref="OperationCanceledException">Your token ended the wait. The stream is of no use after that.</exception>
    public async Task<LiveEvent> NextAsync(string name, CancellationToken cancellationToken = default)
    {
        using var late = new CancellationTokenSource(_timeout);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(late.Token, cancellationToken);
        await using var close = ended.Token.Register(_close.Cancel);
        var skipped = new List<string>();
        try
        {
            while (await _events.MoveNextAsync())
            {
                var item = _events.Current;
                if (item.EventType == name) return new LiveEvent(name, JsonElement.Parse(item.Data));
                skipped.Add(item.EventType);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new PortaqorTestException($"No event '{name}' came {(late.IsCancellationRequested ? $"in {_timeout.TotalSeconds} seconds" : "before the stream broke")}. {Skipped()}", exception);
        }

        throw new PortaqorTestException($"The host closed the stream before an event '{name}'. {Skipped()}");

        string Skipped() => skipped.Count == 0 ? "There was no other one." : $"Others were: {string.Join(", ", skipped)}.";
    }

    /// <summary>
    /// Sets what the page says about its contact, as <c>view.setPresence(value)</c> does. When this returns, other pages and handlers can see it. It ends with this stream.
    /// </summary>
    /// <param name="details">The type that the scope registers with <c>Details</c>, or an anonymous object with the same members. Null takes them back.</param>
    /// <param name="cancellationToken">Ends the request.</param>
    /// <exception cref="PageException">The host refused the details.</exception>
    /// <exception cref="PortaqorTestException">The stream follows no scope with <c>Details</c>, or may not follow it.</exception>
    public Task SetPresenceAsync(object? details, CancellationToken cancellationToken = default) =>
        _page is { } page && _setPresence is { } set ? set(page, details, cancellationToken) : throw new PortaqorTestException("The stream follows no scope with Details.");

    /// <summary>Closes the stream, as a page does that is left.</summary>
    public async ValueTask DisposeAsync()
    {
        await _close.CancelAsync();
        _response.Dispose();
        try
        {
            await _events.DisposeAsync();
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException)
        {
            // It ends in the middle of a read.
        }

        _close.Dispose();
    }

    internal static async Task<LiveUpdates> OpenAsync(
        HttpResponseMessage response, Func<Guid, object?, CancellationToken, Task>? setPresence, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var stream = new LiveUpdates(response, await response.Content.ReadAsStreamAsync(cancellationToken), timeout);
        try
        {
            var ready = await stream.NextAsync("ready", cancellationToken);
            stream._setPresence = setPresence;
            stream._page = ready.Data.TryGetProperty("page", out var page) ? page.GetGuid() : null;
            stream.IsRefused = ready.Data.GetProperty("refused").GetArrayLength() > 0;
            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }
}
