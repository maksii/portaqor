using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;
using Portaqor.Performance.Roles;

namespace Portaqor.Performance.Endurance;

/// <summary>Streams that stay open over the whole run, each following one row of its contact, and the events that are sent to those rows.</summary>
internal sealed class Followers(HttpClient http, LoadClient client, IReadOnlyList<Contact> contacts)
{
    /// <summary>A stream sends a sign of life every 15 seconds. Silence for this long means that it is dead.</summary>
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(40);

    private readonly List<Follower> _followers = [];
    private readonly ConcurrentDictionary<string, (Guid Item, DateTimeOffset At)> _sent = new(StringComparer.Ordinal);
    private int _resets;
    private int _reconnects;

    public int Resets => Volatile.Read(ref _resets);

    public int Reconnects => Volatile.Read(ref _reconnects);

    public IReadOnlyList<Task> Start(int count, CancellationToken cancellationToken)
    {
        var tasks = new List<Task>(count);
        for (var i = 0; i < count; i++)
        {
            var follower = new Follower(contacts[i % contacts.Count]);
            _followers.Add(follower);
            tasks.Add(FollowAsync(follower, cancellationToken));
        }

        return tasks;
    }

    /// <summary>Sends one event to a followed row, until the product says yes.</summary>
    public async Task<bool> SendAsync(int index, string marker, CancellationToken cancellationToken)
    {
        var contact = contacts[index % Math.Min(contacts.Count, Math.Max(1, _followers.Count))];
        var item = contact.Items[0];
        var body = JsonSerializer.Serialize(new MarkedNotify(item, marker), JsonSerializerOptions.Web);
        var key = Guid.NewGuid().ToString("N");
        var at = DateTimeOffset.UtcNow;
        var answer = await client.UntilDefiniteAsync(address =>
        {
            var request = LoadClient.Page(HttpMethod.Post, $"{address}/v1/{World.Site}/operations/endure.notify", contact, key);
            request.Content = LoadClient.Json(body);
            return request;
        }, cancellationToken);
        if (answer.Accepted) _sent[marker] = (item, at);
        return answer.Accepted;
    }

    /// <summary>Accepted events that a follower of the row did not get, although nothing told it to read again.</summary>
    public (int Expected, int Missing) Tally()
    {
        int expected = 0, missing = 0;
        foreach (var (marker, (item, at)) in _sent)
            foreach (var follower in _followers.Where(follower => follower.Item == item && follower.ReadyAt <= at))
            {
                if (follower.LastReset >= at) continue;
                expected++;
                if (!follower.Seen.ContainsKey(marker)) missing++;
            }

        return (expected, missing);
    }

    /// <summary>Followers that do not receive an event sent now: they are dead, whatever their connection says.</summary>
    public async Task<int> ProbeAsync(CancellationToken cancellationToken)
    {
        var markers = new Dictionary<Guid, string>();
        for (var i = 0; i < Math.Min(_followers.Count, contacts.Count); i++)
        {
            var marker = $"probe-{i}-{Guid.NewGuid():N}";
            if (await SendAsync(i, marker, cancellationToken)) markers[contacts[i].Items[0]] = marker;
        }

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            var dead = _followers.Count(follower => !markers.TryGetValue(follower.Item, out var marker) || !follower.Seen.ContainsKey(marker));
            if (dead == 0 || DateTime.UtcNow > deadline) return dead;
            await Task.Delay(500, cancellationToken);
        }
    }

    private async Task FollowAsync(Follower follower, CancellationToken stop)
    {
        string? after = null;
        while (!stop.IsCancellationRequested)
        {
            using var alive = CancellationTokenSource.CreateLinkedTokenSource(stop);
            alive.CancelAfter(Silence);
            try
            {
                using var request = follower.Contact.Request(HttpMethod.Post, $"{client.Base}/v1/{World.Site}/events");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                request.Content = JsonContent.Create(new { jobs = Array.Empty<Guid>(), scopes = new[] { new { name = "item", key = follower.Item } }, after });
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, alive.Token);
                response.EnsureSuccessStatusCode();
                await using var body = new LivelyStream(await response.Content.ReadAsStreamAsync(alive.Token), () => alive.CancelAfter(Silence));
                var parser = SseParser.Create(body);
                await foreach (var frame in parser.EnumerateAsync(alive.Token))
                {
                    if (parser.LastEventId.Length > 0) after = parser.LastEventId;
                    if (frame.EventType == "ready") follower.ReadyAt ??= DateTimeOffset.UtcNow;
                    else if (frame.EventType == "reset")
                    {
                        follower.LastReset = DateTimeOffset.UtcNow;
                        Interlocked.Increment(ref _resets);
                    }
                    else if (frame.EventType == "message")
                    {
                        using var message = JsonDocument.Parse(frame.Data);
                        follower.Seen[message.RootElement.GetProperty("data").GetProperty("marker").GetString()!] = true;
                    }
                    else if (frame.EventType == "end") break;
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException
                || (exception is OperationCanceledException && !stop.IsCancellationRequested))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            Interlocked.Increment(ref _reconnects);
        }
    }

    private sealed class Follower(Contact contact)
    {
        public Contact Contact => contact;

        public Guid Item => contact.Items[0];

        public DateTimeOffset? ReadyAt { get; set; }

        public DateTimeOffset? LastReset { get; set; }

        public ConcurrentDictionary<string, bool> Seen { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>Tells about every byte that arrives, also the comments that the parser of the events leaves out.</summary>
    private sealed class LivelyStream(Stream inner, Action arrived) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            if (read > 0) arrived();
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
