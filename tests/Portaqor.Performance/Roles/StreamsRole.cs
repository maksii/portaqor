using Portaqor.Performance.Lab;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Net.Sockets;
using System.Text.Json;

namespace Portaqor.Performance.Roles;

/// <summary>
/// The load generator for live streams: many pages, each with a connection of its own, and a publisher of events. The runner drives it through
/// its control address on port 9000, so that one run can have phases: open, wait, send events, lose an instance, close. It reconnects like the
/// browser client: at once after a planned end, else after a random pause that grows, and never sooner than the server says.
/// </summary>
/// <remarks>
/// <c>POST /open?streams=&amp;rate=</c> opens up to this many streams in all; <c>POST /window?name=</c> starts a period whose events are counted
/// apart; <c>POST /events?rate=&amp;share=</c> sends messages to the contacts of every 1/share-th stream; <c>POST /news?every=</c> sends one
/// message that every stream follows; <c>GET /status</c>; <c>POST /close</c>; <c>GET /result</c>.
/// </remarks>
internal static class StreamsRole
{
    public static async Task<int> RunAsync(string[] args)
    {
        var options = args.Select(argument => argument.Split('=', 2)).ToDictionary(part => part[0], part => part[1], StringComparer.Ordinal);
        // Without a file the runner sends the contacts, as to a generator that runs in another container.
        var contacts = options.TryGetValue("contacts", out var file) ? Contact.Read(file).ToList() : [];
        using var pages = new Pages(options["bases"].Split(','), contacts, options["follow"].Split(','));

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        await using var app = builder.Build();
        app.MapPost("/open", (int streams, double rate) => { pages.Open(streams, rate); });
        app.MapPost("/window", (string name) => { pages.Window(name); });
        app.MapPost("/events", (double rate, double share) => { pages.Events(rate, share); });
        // followers: the pages of all generators that a message of this one reaches. 0: its own.
        app.MapPost("/news", (double every, int? followers) => { pages.News(TimeSpan.FromMilliseconds(every), followers ?? 0); });
        app.MapPost("/contacts", (int first, List<Contact> given) => { (pages.First, pages.Contacts) = (first, given); });
        app.MapGet("/clock", () => pages.ClocksAsync());
        app.MapGet("/status", () => pages.Status());
        app.MapPost("/close", () => pages.CloseAsync());
        app.MapGet("/result", () => pages.Result());
        await app.RunAsync("http://0.0.0.0:9000");
        return 0;
    }

    private sealed record Sent(int Window, long At);

    private sealed class Counted
    {
        public string Name = "";
        public long Published;
        public long PublishFailed;
        public long Expected;
        public long News;
        public long ResetsPosition;
        public long ResetsDelayed;
        public long Reconnects;
        public long Refused;
        public long Failures;
        public long Unauthorized;

        /// <summary>Delay and time of sending, in milliseconds since the epoch.</summary>
        public readonly ConcurrentBag<(float Delay, long At)> Received = [];
    }

    private sealed class Pages : IDisposable
    {
        private readonly string[] _bases;
        public List<Contact> Contacts { get; set; }

        /// <summary>The number of the first of these contacts among all, when the runner split them between generators.</summary>
        public int First { get; set; }
        private readonly string[] _follow;
        private readonly HttpClient _client;

        // A load balancer knows its instances by address. Looked up for every connection, the name of a killed container holds threads for
        // seconds, and then the generator itself stalls: its events arrive late and its answers to the runner too.
        private readonly ConcurrentDictionary<string, IPAddress> _addresses = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Task> _lookups = new(StringComparer.Ordinal);

        private readonly Lock _lock = new();
        private CancellationTokenSource _close = new();
        private readonly List<Task> _streams = [];
        private readonly List<Task> _senders = [];
        private readonly ConcurrentDictionary<int, int> _followers = new();
        private readonly ConcurrentDictionary<(int Stream, Guid Note), bool> _seen = new();
        private readonly ConcurrentDictionary<int, Guid> _jobs = new();
        private readonly List<Counted> _windows = [new() { Name = "open" }];
        private readonly ConcurrentDictionary<string, int> _messages = new(StringComparer.Ordinal);
        private volatile Counted _now;
        private Task _opening = Task.CompletedTask;
        private CancellationTokenSource _events = new();
        private CancellationTokenSource _news = new();
        private int _opened;
        private int _ready;
        private int _connected;
        private int _publisher;
        private int _sending;

        public Pages(string[] bases, List<Contact> contacts, string[] follow)
        {
            (_bases, Contacts, _follow, _now) = (bases, contacts, follow, _windows[0]);
            _client = new HttpClient(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10), ConnectCallback = ConnectAsync })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }

        private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
        {
            var host = context.DnsEndPoint.Host;
            if (!_addresses.TryGetValue(host, out var address))
            {
                await LookUpAsync(host).WaitAsync(cancellationToken);
                if (!_addresses.TryGetValue(host, out address)) throw new SocketException((int)SocketError.HostNotFound);
            }

            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(address, context.DnsEndPoint.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                // A container that starts again can have another address.
                _ = LookUpAsync(host);
                throw;
            }
        }

        /// <summary>One lookup of a name at a time. A name that is not known keeps its last address.</summary>
        private Task LookUpAsync(string host)
        {
            return _lookups.AddOrUpdate(host, Start, (name, running) => running.IsCompleted ? Start(name) : running);

            async Task Start(string name)
            {
                try
                {
                    _addresses[name] = (await Dns.GetHostAddressesAsync(name, AddressFamily.InterNetwork, _close.Token))[0];
                }
                catch (SocketException)
                {
                    // The container is gone for now.
                }
            }
        }

        public void Dispose()
        {
            _client.Dispose();
            _close.Dispose();
            _events.Dispose();
            _news.Dispose();
        }

        public void Open(int streams, double rate)
        {
            // After a close the next opening starts again from nothing. The counts stay until here, for the result.
            if (_close.IsCancellationRequested)
            {
                _close.Dispose();
                _close = new CancellationTokenSource();
                _streams.Clear();
                _followers.Clear();
                _jobs.Clear();
                (_opened, _ready) = (0, 0);
            }

            var previous = _opening;
            _opening = Task.Run(async () =>
            {
                await previous;
                var clock = Stopwatch.StartNew();
                var from = _opened;
                for (var i = from; i < streams && !_close.IsCancellationRequested; i++)
                {
                    var due = TimeSpan.FromSeconds((i - from) / rate) - clock.Elapsed;
                    if (due > TimeSpan.Zero) await Task.Delay(due);
                    var stream = i;
                    _streams.Add(Task.Run(() => FollowAsync(stream)));
                    _opened = i + 1;
                }
            });
        }

        public void Window(string name)
        {
            lock (_lock)
            {
                var window = new Counted { Name = name };
                _windows.Add(window);
                _now = window;
            }
        }

        public object Status() => new
        {
            opened = _opened,
            ready = Volatile.Read(ref _ready),
            connected = Volatile.Read(ref _connected),
            jobs = _jobs.Count,
            refused = Sum(window => window.Refused),
            expected = Sum(window => Interlocked.Read(ref window.Expected)),
            received = (long)_seen.Count,
            sending = Volatile.Read(ref _sending),
            failures = Sum(window => window.Failures),
            messages = new Dictionary<string, int>(_messages),
        };

        private long Sum(Func<Counted, long> value)
        {
            lock (_lock) return _windows.Sum(value);
        }

        /// <summary>One message for each contact of the group and second when <paramref name="rate"/> is the size of the group.</summary>
        public void Events(double rate, double share)
        {
            _events.Cancel();
            _events = CancellationTokenSource.CreateLinkedTokenSource(_close.Token);
            if (rate <= 0) return;
            var every = (int)Math.Max(1, Math.Round(1 / share));
            var group = Enumerable.Range(0, _opened).Where(stream => stream % every == 0).Select(stream => stream % Contacts.Count).Distinct().ToArray();
            var token = _events.Token;
            // A tick already sleeping when the rate changes may still publish as the next window opens.
            var window = _now;
            _senders.Add(Task.Run(async () =>
            {
                // Ten calls a second, so that the events are spread and not sent in one burst.
                const int PerSecond = 10;
                var clock = Stopwatch.StartNew();
                long sent = 0;
                var next = 0;
                var calls = new List<Task>();
                for (var tick = 1; !token.IsCancellationRequested; tick++)
                {
                    var due = TimeSpan.FromSeconds((double)tick / PerSecond) - clock.Elapsed;
                    if (due > TimeSpan.Zero) await Task.Delay(due, CancellationToken.None);
                    var count = (int)((long)(rate * tick / PerSecond) - sent);
                    sent += count;
                    // At most 100 receivers in one call, which keeps the body small.
                    for (var left = count; left > 0; left -= 100)
                    {
                        var contacts = new int[Math.Min(100, left)];
                        for (var i = 0; i < contacts.Length; i++) contacts[i] = group[next++ % group.Length];
                        calls.Add(PublishAsync(window, contacts, news: false));
                    }

                    calls.RemoveAll(call => call.IsCompletedSuccessfully);
                }

                await Task.WhenAll(calls);
            }));
        }

        /// <summary>
        /// How far the clock of each instance is ahead of this one, in milliseconds: the delay of an event is the difference of the two clocks.
        /// Of twenty questions the one with the shortest way there and back counts.
        /// </summary>
        public async Task<object> ClocksAsync()
        {
            var clocks = new List<object>();
            foreach (var address in _bases)
            {
                (double Offset, double Way) best = (0, double.MaxValue);
                for (var i = 0; i < 20; i++)
                {
                    var from = DateTimeOffset.UtcNow;
                    var clock = Stopwatch.StartNew();
                    var there = long.Parse(await _client.GetStringAsync(new Uri($"{address}/perf/time")), CultureInfo.InvariantCulture);
                    var way = clock.Elapsed.TotalMilliseconds;
                    if (way < best.Way) best = (there - from.ToUnixTimeMilliseconds() - (way / 2), way);
                }

                clocks.Add(new { address, offset = Math.Round(best.Offset, 1), way = Math.Round(best.Way, 1) });
            }

            return clocks;
        }

        public void News(TimeSpan every, int followers)
        {
            _news.Cancel();
            _news = CancellationTokenSource.CreateLinkedTokenSource(_close.Token);
            if (every <= TimeSpan.Zero) return;
            var token = _news.Token;
            var window = _now;
            _senders.Add(Task.Run(async () =>
            {
                var clock = Stopwatch.StartNew();
                var calls = new List<Task>();
                for (var i = 0; !token.IsCancellationRequested; i++)
                {
                    calls.Add(PublishAsync(window, [], news: true, followers));
                    var due = (every * (i + 1)) - clock.Elapsed;
                    if (due > TimeSpan.Zero) await Task.Delay(due, CancellationToken.None);
                }

                await Task.WhenAll(calls);
            }));
        }

        private async Task PublishAsync(Counted window, int[] contacts, bool news, int followers = 0)
        {
            Interlocked.Increment(ref _sending);
            try
            {
                await SendAsync(window, contacts, news, followers);
            }
            finally
            {
                Interlocked.Decrement(ref _sending);
            }
        }

        private async Task SendAsync(Counted window, int[] contacts, bool news, int followers)
        {
            int number;
            lock (_lock) number = _windows.IndexOf(window);
            var turn = Interlocked.Increment(ref _publisher);
            var publisher = Contacts[Contacts.Count - 1 - (turn % Contacts.Count)];
            var expected = news ? followers > 0 ? followers : Volatile.Read(ref _ready) : contacts.Sum(contact => _followers.GetValueOrDefault(contact));
            for (var attempt = 0; ; attempt++)
            {
                using var request = publisher.Request(HttpMethod.Post, $"{_bases[(turn + attempt) % _bases.Length]}/v1/{World.Site}/operations/broadcast");
                request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
                request.Content = JsonContent.Create(new { window = number, contacts = contacts.Select(number => World.Contact(First + number)).ToArray(), news });
                try
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    using var response = await _client.SendAsync(request, limit.Token);
                    response.EnsureSuccessStatusCode();
                    Interlocked.Add(ref window.Published, news ? 1 : contacts.Length);
                    Interlocked.Add(ref window.News, news ? 1 : 0);
                    Interlocked.Add(ref window.Expected, expected);
                    return;
                }
                catch (HttpRequestException exception) when (exception.HttpRequestError is HttpRequestError.ConnectionError && attempt < _bases.Length - 1)
                {
                    // That instance is gone. The call was not sent, so another one gets it.
                }
                catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
                {
                    Interlocked.Increment(ref window.PublishFailed);
                    Report($"publish: {exception.Message}");
                    return;
                }
            }
        }

        private void Report(string message)
        {
            if (_messages.Count < 20) _messages.AddOrUpdate(message, 1, (_, count) => count + 1);
            else if (_messages.ContainsKey(message)) _messages.AddOrUpdate(message, 1, (_, count) => count + 1);
        }

        private async Task FollowAsync(int stream)
        {
            var number = stream % Contacts.Count;
            var contact = Contacts[number];
            // Every instance gets its share, also with several generators, and the streams of one contact go to different instances.
            var target = (First + number + (stream / Contacts.Count)) % _bases.Length;
            string? after = null;
            var counted = false;
            var lost = 0;
            var stop = _close.Token;
            var jobs = Array.Empty<Guid>();
            if (_follow.Contains("job"))
            {
                jobs = [await JobAsync(number, contact, _bases[target], stop)];
                if (jobs[0] == Guid.Empty) return;
            }

            var scopes = _follow.Where(name => name != "job" && name != "none")
                .Select(name => new { name, key = name == "item" ? contact.Items[0].ToString("D") : "all" }).ToArray();

            while (!stop.IsCancellationRequested)
            {
                var opened = Stopwatch.GetTimestamp();
                var ready = false;
                var reason = "";
                TimeSpan pause;
                try
                {
                    using var request = contact.Request(HttpMethod.Post, $"{_bases[target]}/v1/{World.Site}/events");
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                    request.Content = JsonContent.Create(new { jobs, scopes, after });
                    using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop);
                    if (response.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests)
                    {
                        Interlocked.Increment(ref _now.Refused);
                        lost++;
                        target = (target + 1) % _bases.Length;
                        pause = Max(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5), Backoff(lost));
                    }
                    else
                    {
                        if (response.StatusCode is HttpStatusCode.Unauthorized) Interlocked.Increment(ref _now.Unauthorized);
                        response.EnsureSuccessStatusCode();
                        var parser = SseParser.Create(await response.Content.ReadAsStreamAsync(stop));
                        await foreach (var frame in parser.EnumerateAsync(stop))
                        {
                            if (parser.LastEventId.Length > 0) after = parser.LastEventId;
                            if (frame.EventType == "message")
                            {
                                Receive(stream, frame.Data);
                            }
                            else if (frame.EventType == "ready" && !ready)
                            {
                                ready = true;
                                Interlocked.Increment(ref _connected);
                                if (!counted)
                                {
                                    counted = true;
                                    Interlocked.Increment(ref _ready);
                                    _followers.AddOrUpdate(number, 1, (_, followers) => followers + 1);
                                }
                            }
                            else if (frame.EventType == "reset")
                            {
                                if (frame.Data.Contains("position", StringComparison.Ordinal)) Interlocked.Increment(ref _now.ResetsPosition);
                                else Interlocked.Increment(ref _now.ResetsDelayed);
                            }
                            else if (frame.EventType == "end")
                            {
                                reason = frame.Data;
                                break;
                            }
                        }

                        Interlocked.Increment(ref _now.Reconnects);
                        var planned = reason.Contains("time", StringComparison.Ordinal);
                        lost = Stopwatch.GetElapsedTime(opened) >= TimeSpan.FromSeconds(30) ? 0 : lost + 1;
                        if (!planned) Report($"stream ended: {(reason.Length == 0 ? "connection lost" : reason)}");
                        pause = planned && lost == 0 ? TimeSpan.FromSeconds(Random.Shared.NextDouble()) : Backoff(lost);
                    }
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or OperationCanceledException)
                {
                    if (stop.IsCancellationRequested) return;
                    Interlocked.Increment(ref _now.Failures);
                    Report($"stream: {exception.Message}");
                    lost = Stopwatch.GetElapsedTime(opened) >= TimeSpan.FromSeconds(30) ? 1 : lost + 1;
                    // As behind a load balancer: the next attempt reaches another instance.
                    target = (target + 1) % _bases.Length;
                    pause = Backoff(lost);
                }
                finally
                {
                    if (ready) Interlocked.Decrement(ref _connected);
                }

                try
                {
                    await Task.Delay(pause, stop);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private void Receive(int stream, string text)
        {
            var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var message = JsonDocument.Parse(text);
            var data = message.RootElement.GetProperty("data");
            if (!_seen.TryAdd((stream, data.GetProperty("id").GetGuid()), true)) return;
            Counted window;
            lock (_lock) window = _windows[data.GetProperty("window").GetInt32()];
            var sent = data.GetProperty("at").GetInt64();
            window.Received.Add((at - sent, sent));
            Sampler.Add("receive", at - sent);
        }

        /// <summary>The job that the streams of this contact follow. The first of them starts it.</summary>
        private async Task<Guid> JobAsync(int number, Contact contact, string address, CancellationToken stop)
        {
            for (var attempt = 1; !stop.IsCancellationRequested; attempt++)
            {
                if (_jobs.TryGetValue(number, out var known)) return known;
                using var request = contact.Request(HttpMethod.Post, $"{address}/v1/{World.Site}/jobs/work");
                // The same key for both streams of the contact, so there is one job.
                request.Headers.Add("Idempotency-Key", $"perf-follow-{number:x8}-0000000000000000");
                request.Content = JsonContent.Create(new { milliseconds = 0 });
                try
                {
                    using var response = await _client.SendAsync(request, stop);
                    response.EnsureSuccessStatusCode();
                    using var answer = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(stop));
                    var id = answer.RootElement.EnumerateObject()
                        .Select(property => property.Value.ValueKind is JsonValueKind.String && property.Value.TryGetGuid(out var guid) ? guid : Guid.Empty)
                        .First(guid => guid != Guid.Empty);
                    return _jobs.GetOrAdd(number, id);
                }
                catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or JsonException or OperationCanceledException)
                {
                    if (stop.IsCancellationRequested) break;
                    Report($"job: {exception.Message}");
                    await Task.Delay(Backoff(Math.Min(attempt, 4)), CancellationToken.None);
                }
            }

            return Guid.Empty;
        }

        public async Task CloseAsync()
        {
            await _events.CancelAsync();
            await _news.CancelAsync();
            await Task.WhenAll(_senders);
            // Events that are still on their way.
            await Task.Delay(TimeSpan.FromSeconds(3));
            await _close.CancelAsync();
            await _opening;
            await Task.WhenAll(_streams);
        }

        public object Result()
        {
            lock (_lock)
            {
                return new { opened = _opened, ready = _ready, messages = new Dictionary<string, int>(_messages), windows = _windows.Select(Of).ToDictionary(e => e.Name) };
            }
        }

        private static Tally Of(Counted window)
        {
            var all = window.Received.ToArray();
            var sorted = all.Select(entry => (double)entry.Delay).Order().ToArray();
            double At(double share) => sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(share * sorted.Length))];
            // By the second of sending, in slices of ten seconds, to see when the delay came back to normal.
            var slices = all.GroupBy(entry => entry.At / 10_000).OrderBy(group => group.Key).Select(group =>
            {
                var values = group.Select(entry => (double)entry.Delay).Order().ToArray();
                return new Slice(group.Key * 10_000, values.Length, values[Math.Min(values.Length - 1, (int)(0.95 * values.Length))],
                    group.Min(entry => entry.At), group.Max(entry => entry.At + (long)entry.Delay));
            }).ToList();
            return new Tally(window.Name, window.Published, window.PublishFailed, window.News, window.Expected, all.Length,
                At(0.5), At(0.95), At(0.99), sorted.Length == 0 ? 0 : sorted[^1], window.Reconnects, window.Refused, window.Failures,
                window.ResetsPosition, window.ResetsDelayed, window.Unauthorized, slices);
        }

        private static TimeSpan Backoff(int lost) =>
            TimeSpan.FromSeconds(Random.Shared.NextDouble() * Math.Min(30, 5 * Math.Pow(2, Math.Max(0, lost - 1))));

        private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
    }
}

internal sealed record Slice(long From, long Received, double P95, long FirstSent, long LastReceived);

/// <summary>What happened to the events that were sent in one period, and to the streams during it.</summary>
internal sealed record Tally(
    string Name, long Published, long PublishFailed, long News, long Expected, long Received, double P50, double P95, double P99, double Max,
    long Reconnects, long Refused, long Failures, long ResetsPosition, long ResetsDelayed, long Unauthorized, IReadOnlyList<Slice> Slices);

/// <summary>A contact as the runner prepared it: its token and its rows.</summary>
internal sealed record Contact(string Token, IReadOnlyList<Guid> Items)
{
    public static IReadOnlyList<Contact> Read(string file) =>
        JsonSerializer.Deserialize<List<Contact>>(File.ReadAllText(file), JsonSerializerOptions.Web)!;

    public HttpRequestMessage Request(HttpMethod method, string address)
    {
        var request = new HttpRequestMessage(method, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        request.Headers.Add("Origin", World.Origin);
        request.Headers.Add("Portaqor-Client", "1.0.0");
        return request;
    }
}
