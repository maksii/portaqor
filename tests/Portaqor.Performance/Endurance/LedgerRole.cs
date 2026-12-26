using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Portaqor.Performance.Roles;

namespace Portaqor.Performance.Endurance;

/// <summary>
/// The world around the product in the endurance scenario, in one container: the load generator, the outside service, the receiver of the webhooks
/// and the ledger. The runner steers it through <c>/control</c>.
/// Arguments: bases, contacts (file), dataverse (control address), streams, and calls, creates, public, jobs, uploads, hooks, changes, notify as
/// pieces of work a second.
/// </summary>
internal static class LedgerRole
{
    public static async Task<int> RunAsync(string[] args)
    {
        var options = args.Select(argument => argument.Split('=', 2)).ToDictionary(part => part[0], part => part[1], StringComparer.Ordinal);
        using var http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        })
        { Timeout = Timeout.InfiniteTimeSpan };
        await using var load = new Load(http, options);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        await using var app = builder.Build();
        load.Map(app);
        await app.RunAsync($"http://0.0.0.0:{Protocol.LedgerPort}");
        return 0;
    }

    private sealed class Load(HttpClient http, Dictionary<string, string> options) : IAsyncDisposable
    {
        private readonly IReadOnlyList<Contact> _contacts = Contact.Read(options["contacts"]);
        private readonly Uri _dataverse = new(options["dataverse"]);
        private readonly Ledger _ledger = new();
        private readonly CancellationTokenSource _end = new();
        private readonly CancellationTokenSource _newWork = new();
        private readonly List<Task> _loops = [];
        private readonly ConcurrentDictionary<string, long> _counts = new(StringComparer.Ordinal);
        private int _inFlight;
        private LoadClient _client = null!;
        private Followers _followers = null!;

        public void Map(WebApplication app)
        {
            _client = new LoadClient(http, options["bases"].Split(','));
            _followers = new Followers(http, _client, _contacts);
            app.MapGet("/ready", () => "ready");

            // The product's side: webhooks and the outside service.
            app.MapPost("/webhooks", ReceiveAsync);
            app.MapPost("/service/effects", IResult (EffectCall effect, HttpRequest request) =>
            {
                if (IsDown) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                _ledger.Effect(effect.Marker, Kind(effect.Kind), request.Headers["Idempotency-Key"].ToString());
                return Results.Ok();
            });
            app.MapPost("/service/changes", IResult (ChangeReport report) =>
            {
                if (IsDown) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                _ledger.ChangesReported(report);
                return Results.Ok();
            });

            // The runner's side.
            app.MapPost("/control/start", Start);
            app.MapPost("/control/stop", () => _newWork.CancelAsync());
            app.MapGet("/control/status", () => new { inFlight = _inFlight, open = _ledger.Open().Count, changes = _ledger.OpenChanges() });
            app.MapPost("/control/down", (double seconds) => { _downUntil = DateTimeOffset.UtcNow.AddSeconds(seconds); });
            app.MapPost("/control/broke", (string kind) => _ledger.Broke(kind, DateTimeOffset.UtcNow));
            app.MapPost("/control/burst", BurstAsync);
            app.MapPost("/control/lose", LoseAsync);
            app.MapPost("/control/probe", async (CancellationToken cancellationToken) => new { dead = await _followers.ProbeAsync(cancellationToken) });
            app.MapGet("/control/report", ReportAsync);
        }

        private double Rate(string name) => double.Parse(options[name], CultureInfo.InvariantCulture);

        private void Count(string name, long by = 1) => _counts.AddOrUpdate(name, by, (_, count) => count + by);

        private static WorkKind Kind(string kind) => Enum.Parse<WorkKind>(kind, ignoreCase: true);

        private void Start()
        {
            var stop = _newWork.Token;
            _loops.AddRange(_followers.Start(int.Parse(options["streams"], CultureInfo.InvariantCulture), _end.Token));
            _loops.Add(EveryAsync("calls", CallAsync, stop));
            _loops.Add(EveryAsync("public", PublicAsync, stop));
            _loops.Add(EveryAsync("creates", CreateAsync, stop));
            _loops.Add(EveryAsync("jobs", i => StartJobAsync($"job-{i}", i, 0), stop));
            _loops.Add(EveryAsync("uploads", UploadAsync, stop));
            _loops.Add(EveryAsync("hooks", i => HookAsync($"hook-{i}", i), stop));
            _loops.Add(EveryAsync("changes", ChangeAsync, stop));
            _loops.Add(EveryAsync("notify", i => SendEventAsync(i), stop));
            _loops.Add(PollAsync(_end.Token));
        }

        /// <summary>Starts one piece of work at each due time, without waiting for the one before. Too many unfinished ones are skipped and counted.</summary>
        private async Task EveryAsync(string name, Func<int, Task> work, CancellationToken stop)
        {
            var rate = Rate(name);
            if (rate <= 0) return;
            var started = TimeProvider.System.GetTimestamp();
            for (var i = 0; !stop.IsCancellationRequested; i++)
            {
                var due = TimeSpan.FromSeconds(i / rate) - TimeProvider.System.GetElapsedTime(started);
                if (due > TimeSpan.Zero)
                {
                    try
                    {
                        await Task.Delay(due, stop);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }

                if (Volatile.Read(ref _inFlight) >= 4000)
                {
                    Count($"{name}.skipped");
                    continue;
                }

                Run(name, work(i));
            }
        }

        private void Run(string name, Task work)
        {
            Interlocked.Increment(ref _inFlight);
            _ = WatchAsync();

            async Task WatchAsync()
            {
                try
                {
                    await work;
                }
                catch (OperationCanceledException)
                {
                    // The run ends.
                }
#pragma warning disable CA1031 // A fault of the generator must be seen in the report, not end the run.
                catch (Exception exception)
                {
                    Count($"{name}.generator_fault");
                    await Console.Error.WriteLineAsync($"{name}: {exception}");
                }
#pragma warning restore CA1031
                finally
                {
                    Interlocked.Decrement(ref _inFlight);
                }
            }
        }

        private Contact At(int index) => _contacts[index % _contacts.Count];

        private void Seen(string name, Answer answer)
        {
            Count($"{name}.sent");
            if (answer.Accepted) Count($"{name}.accepted");
            else Count($"{name}.{(answer.Unknown ? "unknown" : "refused")}.{answer.Status}.{answer.Code}");
        }

        private static HttpRequestMessage Operation(string address, string name, Contact? contact, string json, string? key)
        {
            var request = LoadClient.Page(HttpMethod.Post, $"{address}/v1/{World.Site}/operations/{name}", contact, key);
            request.Content = LoadClient.Json(json);
            return request;
        }

        private static string Json<T>(T value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

        private static string NewKey() => Guid.NewGuid().ToString("N");

        /// <summary>Calls are sent once: they are not accepted work, so only their failures are counted.</summary>
        private async Task CallAsync(int i)
        {
            var contact = At(i);
            var (name, json, key) = (i % 4) switch
            {
                0 => ("ping", Json(new PingInput("x")), (string?)null),
                1 => ("read", Json(new ItemInput(contact.Items[0])), null),
                2 => ("list", "{}", null),
                _ => ("save", Json(new SaveInput(contact.Items[1 % contact.Items.Count], new string('y', 512))), NewKey()),
            };
            var answer = await _client.OnceAsync(address => Operation(address, name, contact, json, key), _end.Token);
            Count("calls.sent");
            if (answer.Status != 200) Count($"calls.failed.{answer.Status}.{answer.Code}");
        }

        private async Task PublicAsync(int i)
        {
            var json = Json(new PublicQuestion($"r{i}"));
            var answer = await _client.OnceAsync(address => Operation(address, "endure.public", null, json, null), _end.Token);
            Count("public.sent");
            if (answer.Status != 200) Count($"public.failed.{answer.Status}.{answer.Code}");
        }

        private async Task CreateAsync(int i)
        {
            var marker = $"create-{i}";
            var contact = At(i);
            var key = NewKey();
            var answer = await _client.UntilDefiniteAsync(address => Operation(address, "endure.create", contact, Json(new CreateInput(marker)), key), _end.Token);
            Seen("create", answer);
            if (answer.Accepted) _ledger.Accept(marker, WorkKind.Create, DateTimeOffset.UtcNow);
        }

        private async Task<Answer> StartJobAsync(string marker, int index, int waitSeconds)
        {
            var contact = At(index);
            var json = Json(new EndureJobInput(marker, contact.Items[0], waitSeconds));
            var key = NewKey();
            var answer = await _client.UntilDefiniteAsync(address => Job(address, "endure.job", contact, key, LoadClient.Json(json)), _end.Token);
            Accepted("job", marker, WorkKind.Job, index, answer);
            return answer;
        }

        private static HttpRequestMessage Job(string address, string type, Contact contact, string key, HttpContent content)
        {
            var request = LoadClient.Page(HttpMethod.Post, $"{address}/v1/{World.Site}/jobs/{type}", contact, key);
            request.Content = content;
            return request;
        }

        private void Accepted(string name, string marker, WorkKind kind, int index, Answer answer)
        {
            Seen(name, answer);
            if (answer.Accepted)
                _ledger.Accept(marker, kind, DateTimeOffset.UtcNow, answer.Body?["id"]?.GetValue<Guid>(), (index % _contacts.Count).ToString(CultureInfo.InvariantCulture));
        }

        private async Task UploadAsync(int i)
        {
            var marker = $"upload-{i}";
            var contact = At(i);
            var text = new StringBuilder("marker,value\n");
            var lines = Random.Shared.Next(500, 4000);
            for (var line = 0; line < lines; line++) text.Append(CultureInfo.InvariantCulture, $"{marker},{line:D8}\n");
            var bytes = Encoding.UTF8.GetBytes(text.ToString());
            var json = Json(new UploadInput(marker, Convert.ToHexStringLower(SHA256.HashData(bytes))));
            var key = NewKey();
            var answer = await _client.UntilDefiniteAsync(address =>
            {
                var file = new ByteArrayContent(bytes);
                file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
                var content = new MultipartFormDataContent { { LoadClient.Json(json), "input" }, { file, "file", $"{marker}.csv" } };
                return Job(address, "endure.upload", contact, key, content);
            }, _end.Token);
            Accepted("upload", marker, WorkKind.Upload, i, answer);
        }

        /// <summary>An event of another system. One in ten is sent twice at once, one in twenty again later: each must still do one thing.</summary>
        private async Task HookAsync(string marker, int i)
        {
            var body = Encoding.UTF8.GetBytes(Json(new PaidEvent(marker)));
            Task<Answer> SendAsync() => _client.UntilDefiniteAsync(address => Signed(address, marker, body), _end.Token);
            var first = SendAsync();
            var twin = i % 10 == 3 ? SendAsync() : null;
            var answer = await first;
            Seen("hook", answer);
            if (answer.Accepted) _ledger.Accept(marker, WorkKind.Hook, DateTimeOffset.UtcNow);
            if (twin is not null && (await twin).Accepted) _ledger.Accept(marker, WorkKind.Hook, DateTimeOffset.UtcNow);
            if (i % 20 == 7)
            {
                await Task.Delay(TimeSpan.FromSeconds(20), _end.Token);
                if ((await SendAsync()).Accepted) _ledger.Accept(marker, WorkKind.Hook, DateTimeOffset.UtcNow);
            }
        }

        private static HttpRequestMessage Signed(string address, string id, byte[] body)
        {
            var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var request = new HttpRequestMessage(HttpMethod.Post, $"{address}/v1/hooks/shop/order.paid") { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Add("webhook-id", id);
            request.Headers.Add("webhook-timestamp", time);
            request.Headers.Add("webhook-signature", Signature(Protocol.CallerSecret, id, time, body));
            return request;
        }

        /// <summary>Of Standard Webhooks, computed here and not by the product.</summary>
        private static string Signature(string secret, string id, string time, byte[] body) => "v1," + Convert.ToBase64String(HMACSHA256.HashData(
            Convert.FromBase64String(secret["whsec_".Length..]), (byte[])[.. Encoding.UTF8.GetBytes($"{id}.{time}."), .. body]));

        /// <summary>The fault <c>sink</c>: until then the receiver and the outside service refuse, and record nothing.</summary>
        private DateTimeOffset _downUntil;

        private bool IsDown => DateTimeOffset.UtcNow < _downUntil;

        private async Task<IResult> ReceiveAsync(HttpRequest request, CancellationToken cancellationToken)
        {
            if (IsDown)
            {
                Count("webhooks.refused");
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            using var copy = new MemoryStream();
            await request.Body.CopyToAsync(copy, cancellationToken);
            var body = copy.ToArray();
            var id = request.Headers["webhook-id"].ToString();
            var expected = Signature(Protocol.ReceiverSecret, id, request.Headers["webhook-timestamp"].ToString(), body);
            if (!request.Headers["webhook-signature"].ToString().Split(' ').Contains(expected, StringComparer.Ordinal))
            {
                Count("webhooks.bad_signature");
                return Results.Unauthorized();
            }

            using var document = JsonDocument.Parse(body);
            var done = document.RootElement.GetProperty("data").Deserialize<PerfDone>(JsonSerializerOptions.Web)!;
            _ledger.Done(done.Marker, Kind(done.Kind), id, done.Job);
            Count("webhooks.received");
            return Results.Ok();
        }

        private async Task ChangeAsync(int i)
        {
            var marker = $"change-{i}";
            using var added = await http.PostAsync(new Uri(_dataverse, $"/endurance/change?marker={marker}"), null, _end.Token);
            added.EnsureSuccessStatusCode();
            var answer = await added.Content.ReadFromJsonAsync<CreatedRow>(_end.Token);
            _ledger.ChangeCreated(marker, answer!.Id);
            if (i % 4 == 3 && _ledger.DeletableChange() is { } old)
            {
                // Counted as deleted before the request, so that no report can come before the ledger knows.
                _ledger.ChangeDeleted(old);
                using var deleted = await http.PostAsync(new Uri(_dataverse, $"/endurance/delete?id={old}"), null, _end.Token);
                deleted.EnsureSuccessStatusCode();
            }
        }

        private async Task SendEventAsync(int i)
        {
            Count("events.sent");
            if (await _followers.SendAsync(i, $"event-{i}", _end.Token)) Count("events.accepted");
        }

        /// <summary>Asks the state of jobs whose end did not arrive yet, as their page would, to see why.</summary>
        private async Task PollAsync(CancellationToken stop)
        {
            var asked = new Dictionary<string, long>(StringComparer.Ordinal);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), stop);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                var due = _ledger.Open()
                    .Where(item => item.JobId is not null && item.AcceptedAt < DateTimeOffset.UtcNow.AddSeconds(-15))
                    .Where(item => !asked.TryGetValue(item.Marker, out var at) || TimeProvider.System.GetElapsedTime(at) > TimeSpan.FromSeconds(10))
                    .Take(200).ToList();
                foreach (var item in due) asked[item.Marker] = TimeProvider.System.GetTimestamp();
                await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = stop }, async (item, cancellationToken) =>
                {
                    var contact = _contacts[int.Parse(item.Contact!, CultureInfo.InvariantCulture)];
                    var answer = await _client.OnceAsync(address => LoadClient.Page(HttpMethod.Get, $"{address}/v1/{World.Site}/jobs/{item.JobId}", contact), cancellationToken);
                    if (answer.Status == (int)HttpStatusCode.OK)
                        _ledger.State(item.Marker, answer.Body!["state"]!.GetValue<string>(), $"{answer.Body["code"]} {answer.Body["message"]}".Trim());
                    else if (answer.Status is 403 or 404 && item.State != "succeeded")
                        _ledger.State(item.Marker, "gone", $"{answer.Status} {answer.Code}");
                });
            }
        }

        /// <summary>A full queue: many starts and events at once, and one contact who asks for more than it may have unfinished.</summary>
        private async Task<object> BurstAsync(int jobs, int hooks, CancellationToken cancellationToken)
        {
            var number = Interlocked.Increment(ref _bursts);
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = 128, CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(Enumerable.Range(0, jobs), parallel, async (i, _) => await StartJobAsync($"job-burst{number}-{i}", i, 0));
            await Parallel.ForEachAsync(Enumerable.Range(0, hooks), parallel, async (i, _) => await HookAsync($"hook-burst{number}-{i}", 1));

            // One contact, at once, and only once each: what is beyond its limit is refused and is no accepted work.
            var limited = 0;
            var contact = At(number);
            await Parallel.ForEachAsync(Enumerable.Range(0, 40), parallel, async (i, token) =>
            {
                var marker = $"job-greedy{number}-{i}";
                var key = NewKey();
                var json = Json(new EndureJobInput(marker, contact.Items[0], 2));
                var answer = await _client.OnceAsync(address => Job(address, "endure.job", contact, key, LoadClient.Json(json)), token);
                if (answer.Status == 429) Interlocked.Increment(ref limited);
                else Accepted("job", marker, WorkKind.Job, number, answer);
            });
            Count("burst.limited", limited);
            return new { jobs, hooks, limited };
        }

        private int _bursts;

        /// <summary>The job that the runner deletes, to prove that the ledger sees a lost job.</summary>
        private async Task<object> LoseAsync()
        {
            var marker = $"{Protocol.LosePrefix}{Guid.NewGuid():N}";
            var answer = await StartJobAsync(marker, 7, 30);
            return new { marker, id = answer.Body?["id"]?.GetValue<Guid>() };
        }

        private async Task<object> ReportAsync(CancellationToken cancellationToken)
        {
            var created = await http.GetFromJsonAsync<List<string>>(new Uri(_dataverse, "/endurance/created?prefix=create-"), cancellationToken);
            var (expected, missing) = _followers.Tally();
            return new
            {
                accounts = _ledger.Reconcile(created!),
                events = new { expected, missing, resets = _followers.Resets, reconnects = _followers.Reconnects },
                counts = new SortedDictionary<string, long>(_counts, StringComparer.Ordinal),
            };
        }

        public async ValueTask DisposeAsync()
        {
            await _newWork.CancelAsync();
            await _end.CancelAsync();
            await Task.WhenAll(_loops);
            _newWork.Dispose();
            _end.Dispose();
        }
    }
}
