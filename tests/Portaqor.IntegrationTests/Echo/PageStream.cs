using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>One event as a page gets it.</summary>
internal sealed record PageEventText(string? Id, string Event, string Data)
{
    /// <summary>Name and data, for short comparisons.</summary>
    public override string ToString() => $"{Event} {Data}";

    public string Text(string member) => JsonElement.Parse(Data).GetProperty(member).ToString();
}

/// <summary>An open live stream of a test. It reads in the background and keeps everything.</summary>
internal sealed class PageStream : IAsyncDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly HttpRequestMessage _request;
    private readonly CancellationTokenSource _close = new();
    private readonly List<PageEventText> _events = [];
    private readonly StringBuilder _raw = new();
    private readonly Task _reading;
    private int _signs;

    private PageStream(HttpRequestMessage request, HttpResponseMessage response)
    {
        (_request, _response) = (request, response);
        _reading = ReadAsync();
    }

    public HttpStatusCode Status => _response.StatusCode;

    public Version Version => _response.Version;

    public HttpResponseHeaders Headers => _response.Headers;

    public string? ContentType => _response.Content.Headers.ContentType?.ToString();

    /// <summary>Everything so far, without the signs of life.</summary>
    public IReadOnlyList<PageEventText> Events
    {
        get
        {
            lock (_events) return [.. _events];
        }
    }

    /// <summary>Signs of life so far.</summary>
    public int Signs => _signs;

    /// <summary>The text exactly as it came.</summary>
    public string Raw
    {
        get
        {
            lock (_events) return _raw.ToString();
        }
    }

    /// <summary>The server has closed the response, or the connection broke.</summary>
    public bool HasEnded => _reading.IsCompleted;

    /// <summary>The position with which a page would open its next stream.</summary>
    public string? Position => Events.LastOrDefault(received => received.Id is not null)?.Id;

    public static async Task<PageStream> OpenAsync(HttpClient client, string site, object body, string? jobKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/{site}/events")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"), Version = client.DefaultRequestVersion, VersionPolicy = client.DefaultVersionPolicy,
        };
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (jobKey is not null) request.Headers.Add("Portaqor-Job-Key", jobKey);
        return new PageStream(request, await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead));
    }

    /// <summary>Waits until the events after <c>ready</c> are exactly these, given as name and data.</summary>
    public async Task ShowsAsync(params string[] expected)
    {
        await UntilAsync(() => Events.Count(received => received.Event != "ready") >= expected.Length, $"{expected.Length} events");
        Assert.Equal(expected, Events.Where(received => received.Event != "ready").Select(received => received.ToString()));
    }

    public async Task UntilAsync(Func<bool> condition, string what, TimeSpan? within = null)
    {
        for (var watch = Stopwatch.StartNew(); !condition(); await Task.Delay(5))
        {
            if (watch.Elapsed > (within ?? TimeSpan.FromSeconds(15))) Assert.Fail($"No {what}. Status: {Status}. Ended: {HasEnded}. {Raw[..Math.Min(Raw.Length, 300)]} Got: {string.Join("; ", Events.TakeLast(20))}");
        }
    }

    public Task UntilAsync(string name, TimeSpan? within = null) => UntilAsync(() => Events.Any(received => received.Event == name), name, within);

    /// <summary>Lets go of what was read. The stream stays open: for a test that measures memory.</summary>
    public void Forget()
    {
        lock (_events)
        {
            _events.Clear();
            _raw.Clear();
            _raw.Capacity = 0;
            _events.Capacity = 0;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _close.CancelAsync();
        _response.Dispose();
        _request.Dispose();
        await _reading;
        _close.Dispose();
    }

    private async Task ReadAsync()
    {
        try
        {
            using var reader = new StreamReader(await _response.Content.ReadAsStreamAsync(_close.Token), Encoding.UTF8);
            string? id = null, name = null, data = null;
            while (await reader.ReadLineAsync(_close.Token) is { } line)
            {
                lock (_events) _raw.Append(line).Append('\n');
                if (line.StartsWith("id: ", StringComparison.Ordinal)) id = line[4..];
                else if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line[7..];
                else if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
                else if (line.StartsWith(':')) Interlocked.Increment(ref _signs);
                else if (line.Length == 0 && name is not null)
                {
                    lock (_events) _events.Add(new PageEventText(id, name, data!));
                    (id, name, data) = (null, null, null);
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException or HttpRequestException)
        {
            // Closed by the test, or broken off by the server.
        }
    }
}
