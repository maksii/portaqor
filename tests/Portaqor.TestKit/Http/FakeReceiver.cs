using Microsoft.AspNetCore.Http;

namespace Portaqor.TestKit;

/// <summary>Receives webhooks and any other request, keeps them and answers 204 unless the script says something else.</summary>
public sealed class FakeReceiver : IAsyncDisposable
{
    private readonly HttpFixture _server;

    private FakeReceiver(HttpFixture server) => _server = server;

    /// <summary>Starts a receiver on a free loopback port.</summary>
    public static async Task<FakeReceiver> StartAsync() => new(await HttpFixture.StartAsync((context, _) =>
    {
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return Task.CompletedTask;
    }));

    /// <summary>Address of the receiver. Every path works.</summary>
    public Uri Url => _server.Url;

    /// <summary>Everything received so far.</summary>
    public IReadOnlyList<ReceivedRequest> Requests => _server.Requests;

    /// <summary>What to answer instead of 204.</summary>
    public FaultScript Script => _server.Script;

    /// <summary>Forgets the received requests.</summary>
    public void Clear() => _server.Clear();

    /// <summary>Waits until at least this many requests have been answered.</summary>
    public async Task<IReadOnlyList<ReceivedRequest>> WaitForAsync(int count, TimeSpan? within = null)
    {
        await Eventually.TrueAsync(() => Requests.Count(r => r.Status != 0 || r.Aborted) >= count, within, $"{count} requests at the receiver");
        return Requests;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _server.DisposeAsync();
}
