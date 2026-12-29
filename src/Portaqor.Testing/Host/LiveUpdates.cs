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
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(30);

    private readonly HttpResponseMessage _response;
    private readonly CancellationTokenSource _close = new();
    private readonly IAsyncEnumerator<SseItem<string>> _events;

    private LiveUpdates(HttpResponseMessage response, Stream body)
    {
        _response = response;
        _events = SseParser.Create(body).EnumerateAsync(_close.Token).GetAsyncEnumerator(_close.Token);
    }

    /// <summary>The contact may not follow the scope or job. Such a stream stays open and gets no events of it.</summary>
    public bool IsRefused { get; private set; }

    /// <summary>The next event with a name. Events before it with other names are skipped.</summary>
    /// <exception cref="PortaqorTestException">The host closed the stream, or nothing came for 30 seconds.</exception>
    /// <exception cref="OperationCanceledException">Your token ended the wait. The stream is of no use after that.</exception>
    public async Task<LiveEvent> NextAsync(string name, CancellationToken cancellationToken = default)
    {
        using var late = new CancellationTokenSource(Longest);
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
            throw new PortaqorTestException($"No event '{name}' came {(late.IsCancellationRequested ? $"in {Longest.TotalSeconds} seconds" : "before the stream broke")}. {Skipped()}", exception);
        }

        throw new PortaqorTestException($"The host closed the stream before an event '{name}'. {Skipped()}");

        string Skipped() => skipped.Count == 0 ? "There was no other one." : $"Others were: {string.Join(", ", skipped)}.";
    }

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

    internal static async Task<LiveUpdates> OpenAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var stream = new LiveUpdates(response, await response.Content.ReadAsStreamAsync(cancellationToken));
        try
        {
            var ready = await stream.NextAsync("ready", cancellationToken);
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
