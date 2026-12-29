using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Calls;
using Portaqor.TestKit;

namespace Portaqor.Tests.Rift;

/// <summary>Calls of registered services against a real HTTP server.</summary>
public sealed class ServiceClientTests : IAsyncLifetime
{
    private readonly List<IDisposable> _used = [];
    private FakeService _service = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _service = await FakeService.StartAsync();

    public async ValueTask DisposeAsync()
    {
        foreach (var used in _used) used.Dispose();
        await _service.DisposeAsync();
    }

    [Theory]
    [InlineData("0", 1)]
    [InlineData("1", 2)]
    public async Task A_service_may_limit_retries_of_repeatable_requests(string retries, int expected)
    {
        _service.Script.Always(Reply.Status(503, headers: [("Retry-After", "0")]));
        var host = Host(ServiceSignIn.None(), ("MaxRetries", retries));
        await FailsAsync(ErrorCode.Unavailable, () => host.Client().GetAsync("orders", Token));
        Assert.Equal(expected, _service.Requests.Count);
    }

    [Theory]
    [InlineData(ServiceFailure.Temporary, ErrorCode.Unavailable)]
    [InlineData(ServiceFailure.Counted, ErrorCode.Failed)]
    public void Each_action_may_classify_a_refusal_without_exposing_the_service_body(ServiceFailure policy, ErrorCode expected)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("private") };
        var error = Assert.Throws<PortaqorException>(() => response.EnsureAccepted("write", status => status == HttpStatusCode.Conflict ? policy : ServiceFailure.Default));
        Assert.Equal(expected, error.Code);
        Assert.DoesNotContain("private", error.Message, StringComparison.Ordinal);
        Assert.Throws<ObjectDisposedException>(() => response.Content.ReadAsStream(Token));
    }

    [Fact]
    public async Task An_api_key_goes_into_its_header()
    {
        _service.ApiKey = ("X-Key", "secret-1");
        var host = Host(ServiceSignIn.ApiKey("X-Key"), ("Key", "secret-1"));

        using var response = await host.Client().PostAsJsonAsync("orders", new { number = 5 }, Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"number":5}""", _service.Requests.Single().Text);
    }

    [Fact]
    public async Task Basic_authentication_is_a_key_in_the_authorization_header()
    {
        _service.Basic = ("portaqor", "s3cret");
        var host = Host(ServiceSignIn.ApiKey("Authorization"), ("Key", "Basic " + Convert.ToBase64String("portaqor:s3cret"u8)));

        using var response = await host.Client().GetAsync("orders", Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task The_consumer_can_sign_in_with_a_handler_of_its_own()
    {
        _service.ApiKey = ("X-Own", "from-di");
        var host = Host(ServiceSignIn.Handler<OwnHandler>(), services => services.AddSingleton(new OwnSecret("from-di")).AddTransient<OwnHandler>());

        using var first = await host.Client().GetAsync("orders", Token);
        using var second = await host.Client().GetAsync("orders", Token);

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (first.StatusCode, second.StatusCode));
    }

    [Fact]
    public async Task A_request_never_leaves_the_registered_service()
    {
        await using var evil = await FakeReceiver.StartAsync();
        _service.ApiKey = ("X-Key", "secret-1");
        var host = Host(ServiceSignIn.ApiKey("X-Key"), ("Key", "secret-1"), ("Url", new Uri(_service.Url, "/api/").AbsoluteUri));

        foreach (var address in (string[])[evil.Url.AbsoluteUri, $"//{evil.Url.Authority}/x", "/admin", "../admin", "%2e%2e/admin"])
            await FailsAsync(ErrorCode.Failed, () => host.Client().GetAsync(address, Token));

        Assert.Empty(evil.Requests);
        Assert.Empty(_service.Requests);
    }

    [Fact]
    public async Task The_handler_of_the_consumer_cannot_lead_a_request_elsewhere()
    {
        await using var evil = await FakeReceiver.StartAsync();
        var host = Host(ServiceSignIn.Handler<LeadingHandler>(), services => services.AddTransient(_ => new LeadingHandler(evil.Url)));

        await FailsAsync(ErrorCode.Failed, () => host.Client().GetAsync("orders", Token));

        Assert.Empty(evil.Requests);
    }

    [Fact]
    public async Task A_sign_in_handler_cannot_turn_a_read_into_a_write()
    {
        var host = Host(ServiceSignIn.Handler<EditingHandler>(), services => services.AddTransient(_ => new EditingHandler(request => request.Method = HttpMethod.Post)));
        var call = host.Call(readOnly: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Client(call).GetAsync("orders", Token));

        Assert.Empty(_service.Requests);
        Assert.False(call.Effects.Possible);
    }

    [Fact]
    public async Task A_sign_in_handler_can_forward_a_new_message_with_the_same_retry_key()
    {
        _service.Script.Next(Reply.Busy(503, 0));
        var host = Host(ServiceSignIn.Handler<CopyingHandler>(), services => services.AddTransient<CopyingHandler>());
        var call = host.Call();
        using var request = new HttpRequestMessage(HttpMethod.Post, "orders");
        request.Headers.Add("Idempotency-Key", "step-1");

        using var response = await host.Client(call).SendAsync(request, Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, _service.Requests.Count);
        Assert.True(call.Effects.Possible);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_retry_keeps_the_first_signed_path_but_can_use_a_fresh_query(bool changePath)
    {
        _service.Script.Next(Reply.Busy(503, 0));
        var attempt = 0;
        var host = Host(ServiceSignIn.Handler<CopyingHandler>(), services => services.AddTransient(_ => new CopyingHandler(copy =>
        {
            var path = changePath && attempt > 0 ? "other" : "signed";
            copy.RequestUri = new Uri(copy.RequestUri!, $"/{path}/orders?attempt={++attempt}");
        })));
        var call = host.Call();
        using var request = new HttpRequestMessage(HttpMethod.Post, "orders");
        request.Headers.Add("Idempotency-Key", "step-1");

        if (changePath)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.Client(call).SendAsync(request, Token));
            Assert.Equal("/signed/orders?attempt=1", Assert.Single(_service.Requests).Address);
        }
        else
        {
            using var response = await host.Client(call).SendAsync(request, Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(["/signed/orders?attempt=1", "/signed/orders?attempt=2"], _service.Requests.Select(sent => sent.Address));
        }

        Assert.True(call.Effects.Possible);
    }

    [Fact]
    public Task A_copy_cannot_change_the_method() => RejectEditedCopyAsync(copy => copy.Method = HttpMethod.Put);

    [Fact]
    public Task A_copy_cannot_change_the_retry_key() => RejectEditedCopyAsync(copy =>
    {
        copy.Headers.Remove("Idempotency-Key");
        copy.Headers.Add("Idempotency-Key", "other-step");
    });

    [Fact]
    public Task A_copy_cannot_replace_a_repeatable_body_with_a_stream() =>
        RejectEditedCopyAsync(copy => copy.Content = new StreamContent(new MemoryStream("order"u8.ToArray())));

    private async Task RejectEditedCopyAsync(Action<HttpRequestMessage> edit)
    {
        var host = Host(ServiceSignIn.Handler<CopyingHandler>(), services => services.AddTransient(_ => new CopyingHandler(edit)));
        var call = host.Call();
        using var request = new HttpRequestMessage(HttpMethod.Post, "orders") { Content = new StringContent("order") };
        request.Headers.Add("Idempotency-Key", "step-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Client(call).SendAsync(request, Token));

        Assert.Empty(_service.Requests);
        Assert.False(call.Effects.Possible);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("other-step", false)]
    [InlineData(null, true)]
    [InlineData("other-step", true)]
    public async Task A_sign_in_handler_cannot_remove_or_replace_the_key_that_makes_a_retry_safe(string? replacement, bool streamed)
    {
        var host = Host(ServiceSignIn.Handler<EditingHandler>(), services => services.AddTransient(_ => new EditingHandler(message =>
        {
            message.Headers.Remove("Idempotency-Key");
            if (replacement is not null) message.Headers.Add("Idempotency-Key", replacement);
        })));
        using var request = new HttpRequestMessage(HttpMethod.Post, "orders");
        if (streamed) request.Content = new StreamContent(new MemoryStream("order"u8.ToArray()));
        request.Headers.Add("Idempotency-Key", streamed ? $"{Guid.NewGuid():D}/send" : "step-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Client().SendAsync(request, Token));

        Assert.Empty(_service.Requests);
    }

    [Fact]
    public async Task A_stream_keeps_the_job_key_and_is_sent_only_once()
    {
        _service.Script.Next(Reply.Busy(503, 0));
        using var request = new HttpRequestMessage(HttpMethod.Post, "orders") { Content = new StreamContent(new MemoryStream("order"u8.ToArray())) };
        var key = $"{Guid.NewGuid():D}/send";
        request.Headers.Add("Idempotency-Key", key);

        await FailsAsync(ErrorCode.Unavailable, () => Host().Client().SendAsync(request, Token));

        Assert.Equal(key, Assert.Single(_service.Requests).Headers["Idempotency-Key"]);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task A_redirect_is_not_followed(int status)
    {
        await using var other = await FakeReceiver.StartAsync();
        _service.ApiKey = ("X-Key", "secret-1");
        var host = Host(ServiceSignIn.ApiKey("X-Key"), ("Key", "secret-1"));

        foreach (var target in (string[])[other.Url.AbsoluteUri, new Uri(_service.Url, "/elsewhere").AbsoluteUri])
        {
            _service.Script.Next(Reply.Redirect(target, status));
            using var response = await host.Client().GetAsync("orders", Token);
            Assert.Equal(status, (int)response.StatusCode);
        }

        Assert.Empty(other.Requests);
        Assert.All(_service.Requests, request => Assert.Equal("/orders", request.Address));
    }

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("fc00::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:10.0.0.1")]
    public async Task A_name_that_resolves_to_a_private_address_is_refused(string address)
    {
        // One good address does not help: the connection could use the other one.
        var host = Host("https://erp.example.com/", _ => ["93.184.216.34", address], ("AllowedNetworks:0", null));

        var error = await FailsAsync(ErrorCode.Unavailable, () => host.Client().GetAsync("orders", Token));

        Assert.Contains("erp.example.com", error.Message, StringComparison.Ordinal);
        Assert.Contains("AllowedNetworks", Assert.Single(host.Log.Lines, line => line.StartsWith("Warning: ", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_address_in_the_url_is_checked_like_a_name()
    {
        var host = Host("https://10.0.0.1/", null, ("AllowedNetworks:0", null));

        await FailsAsync(ErrorCode.Unavailable, () => host.Client().GetAsync("orders", Token));
    }

    [Fact]
    public async Task The_name_is_resolved_once_and_the_connection_uses_the_checked_address()
    {
        var questions = 0;
        // The second answer would be a refused one, as an attacker with a DNS server of his own gives it.
        var host = Host($"http://erp.example.com:{_service.Url.Port}/", _ => Interlocked.Increment(ref questions) == 1 ? ["127.0.0.1"] : ["10.0.0.1"]);

        using var response = await host.Client().GetAsync("orders", Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, questions);
    }

    [Fact]
    public async Task Plain_http_works_only_into_a_listed_network()
    {
        var host = Host("http://erp.example.com/", _ => ["93.184.216.34"]);

        var error = await FailsAsync(ErrorCode.Unavailable, () => host.Client().GetAsync("orders", Token));

        Assert.Contains("Plain http", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_request_that_only_reads_is_repeated()
    {
        _service.Script.Next(Reply.Status(500), Reply.Drop());
        var host = Host();
        var call = host.Call();

        using var response = await host.Client(call).GetAsync("orders", Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, _service.Requests.Count);
        Assert.False(call.Effects.Possible);
    }

    [Theory]
    [InlineData(408, 2)]
    [InlineData(429, 2)]
    [InlineData(500, 2)]
    [InlineData(504, 2)]
    // The same question gets the same answer.
    [InlineData(400, 1)]
    [InlineData(401, 1)]
    [InlineData(404, 1)]
    [InlineData(409, 1)]
    public async Task Only_an_answer_that_can_change_is_asked_for_again(int status, int requests)
    {
        _service.Script.Next(Reply.Status(status));

        using var response = await Host().Client().GetAsync("orders", Token);

        Assert.Equal(requests, _service.Requests.Count);
        Assert.Equal(requests == 1 ? status : 200, (int)response.StatusCode);
    }

    [Fact]
    public async Task A_request_that_changes_something_is_sent_once()
    {
        _service.Script.Always(Reply.Status(500));
        var host = Host();

        using var response = await host.Client().PostAsJsonAsync("orders", new { number = 5 }, Token);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Single(_service.Requests);
    }

    [Fact]
    public async Task A_request_with_an_idempotency_key_is_repeated()
    {
        _service.Script.Next(Reply.Status(502), Reply.Busy(503, 0));
        var host = Host();
        using var request = new HttpRequestMessage(HttpMethod.Post, "orders") { Content = JsonContent.Create(new { number = 5 }) };
        request.Headers.Add("Idempotency-Key", "step-1");

        using var response = await host.Client().SendAsync(request, Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, _service.Requests.Count);
        Assert.All(_service.Requests, sent => Assert.Equal(("step-1", """{"number":5}"""), (sent.Headers["Idempotency-Key"], sent.Text)));
        Assert.Equal(1, _service.Effects);
    }

    [Theory]
    [InlineData("step-1", "step-2")]
    [InlineData("step-1", "step-1")]
    [InlineData("step-1, step-2", null)]
    [InlineData(" ", null)]
    public async Task An_ambiguous_or_empty_idempotency_key_does_not_make_a_write_safe_to_repeat(string first, string? second)
    {
        _service.Script.Next(Reply.Busy(503, 0));
        using var request = new HttpRequestMessage(HttpMethod.Post, "orders");
        request.Headers.Add("Idempotency-Key", first);
        if (second is not null) request.Headers.Add("Idempotency-Key", second);

        await FailsAsync(ErrorCode.Unavailable, () => Host().Client().SendAsync(request, Token));

        Assert.Single(_service.Requests);
    }

    [Fact]
    public async Task A_service_that_asks_for_a_long_pause_gets_it()
    {
        _service.Script.Always(Reply.Busy(429, 120));
        var host = Host();

        var error = await FailsAsync(ErrorCode.Unavailable, () => host.Client().GetAsync("orders", Token));

        Assert.Equal(TimeSpan.FromSeconds(120), error.RetryAfter);
        Assert.Single(_service.Requests);
    }

    [Fact]
    public async Task A_slow_service_ends_at_the_time_limit()
    {
        _service.Script.Always(Reply.After(TimeSpan.FromMinutes(1)));
        var host = Host(null, ("Timeout", "00:00:01"));
        var watch = Stopwatch.StartNew();

        await FailsAsync(ErrorCode.Unavailable, () => host.Client().PostAsJsonAsync("orders", 1, Token));

        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task The_time_limit_covers_the_body()
    {
        _service.Script.Always(Reply.SlowBody(1000, 10, TimeSpan.FromMilliseconds(100)));
        var host = Host(null, ("Timeout", "00:00:01"), ("MaxParallel", "1"));

        await FailsAsync(ErrorCode.Unavailable, () => host.Client().GetAsync("orders", Token));

        // Also when the handler has taken the answer and does nothing with it.
        using var idle = await host.Client().GetAsync("orders", HttpCompletionOption.ResponseHeadersRead, Token);
        _service.Script.Clear();
        await Eventually.TrueAsync(async () => await SucceedsAsync(host), TimeSpan.FromSeconds(10), "a free slot");
        await FailsAsync(ErrorCode.Unavailable, () => idle.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task A_service_that_keeps_failing_is_left_alone_for_a_while()
    {
        _service.Script.Always(Reply.Status(500));
        var host = Host();
        for (var i = 0; i < 10; i++) (await host.Client().PostAsJsonAsync("orders", i, Token)).Dispose();
        var sent = _service.Requests.Count;
        Assert.Equal(10, sent);

        var error = await FailsAsync(ErrorCode.Unavailable, () => host.Client().PostAsJsonAsync("orders", 11, Token));

        Assert.Equal(sent, _service.Requests.Count);
        Assert.InRange(error.RetryAfter!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(15));
        Assert.Contains(host.Log.Lines, line => line.Contains("fails so often", StringComparison.Ordinal));
    }

    // With a clock that stands still, a call that is repeated by mistake would wait for ever.
    [Fact(Timeout = 30_000)]
    public async Task A_service_that_works_again_gets_calls_again()
    {
        var stop = TestContext.Current.CancellationToken;
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        _service.Script.Always(Reply.Status(500));
        var host = Host(new Uri(_service.Url.AbsoluteUri), null, time, null, null);
        for (var i = 0; i < 10; i++) (await host.Client().PostAsJsonAsync("orders", i, stop)).Dispose();
        await FailsAsync(ErrorCode.Unavailable, () => host.Client().PostAsJsonAsync("orders", 11, stop));
        _service.Script.Clear();

        time.Advance(TimeSpan.FromSeconds(16));

        Assert.True(await SucceedsAsync(host));
        Assert.True(await SucceedsAsync(host));
    }

    [Fact]
    public async Task Each_service_has_its_own_limit_and_refuses_early()
    {
        var release = new TaskCompletionSource();
        _service.Script.Next(Reply.Until(release.Task), Reply.Until(release.Task));
        var host = Host(null, ("MaxParallel", "2"));
        var running = Enumerable.Range(0, 2).Select(_ => host.Client().PostAsJsonAsync("orders", 1, Token)).ToArray();
        await Eventually.TrueAsync(() => _service.Requests.Count == 2);

        // The other one is a separate registration of the same system.
        var other = Host();
        Assert.True(await SucceedsAsync(other));
        var watch = Stopwatch.StartNew();
        await FailsAsync(ErrorCode.Unavailable, () => host.Client().PostAsJsonAsync("orders", 1, Token));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));

        release.SetResult();
        foreach (var response in await Task.WhenAll(running)) response.Dispose();
        Assert.True(await SucceedsAsync(host));
    }

    [Theory]
    [InlineData("GET", 200)]
    [InlineData("HEAD", 200)]
    [InlineData("DELETE", 204)]
    [InlineData("GET", 404)]
    public async Task A_slot_is_free_again_after_every_kind_of_answer(string method, int status)
    {
        if (status != 200) _service.Script.Always(Reply.Status(status), request => request.Method == method && request.Address == "/orders");
        var host = Host(null, ("MaxParallel", "1"));

        for (var i = 0; i < 3; i++)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), "orders");
            using var response = await host.Client().SendAsync(request, Token);
            Assert.Equal(status, (int)response.StatusCode);
        }
    }

    [Theory]
    [InlineData(HttpCompletionOption.ResponseContentRead)]
    [InlineData(HttpCompletionOption.ResponseHeadersRead)]
    public async Task An_endless_body_without_a_length_is_cut(HttpCompletionOption option)
    {
        _service.Script.Always(Reply.SlowBody(100, 256 * 1024, TimeSpan.FromMilliseconds(1)));
        var host = Host(null, ("MaxResponseMb", "1"));

        var error = await FailsAsync(ErrorCode.Failed, async () =>
        {
            var response = await host.Client().GetAsync("orders", option, Token);
            await response.Content.CopyToAsync(Stream.Null, Token);
            return response;
        });

        Assert.Contains("1 MB", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_length_over_the_limit_is_refused_before_the_body()
    {
        // A connection that is reset can overtake its own headers, so this server ends it in good order.
        await using var server = await RawServer.StartAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {5 * 1024 * 1024}\r\n\r\n0123456789"));
        var host = Host(server.Url.AbsoluteUri, null, ("MaxResponseMb", "1"));

        var error = await FailsAsync(ErrorCode.Failed, () => host.Client().GetAsync("orders", HttpCompletionOption.ResponseHeadersRead, Token));

        Assert.Contains("1 MB", error.Message, StringComparison.Ordinal);
        Assert.Contains(host.Log.Lines, line => line.Contains("erp answered GET with 200", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_compressed_body_does_not_grow()
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Optimal, leaveOpen: true)) gzip.Write(new byte[8 * 1024 * 1024]);
        await using var server = await RawServer.StartAsync(
            [.. Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: {packed.Length}\r\n\r\n"), .. packed.ToArray()]);
        var host = Host(server.Url.AbsoluteUri, null, ("MaxResponseMb", "1"));

        var body = await host.Client().GetByteArrayAsync("orders", Token);

        Assert.Equal(packed.ToArray(), body);
        Assert.DoesNotContain("Accept-Encoding", await server.RequestAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_answer_that_breaks_off_is_no_answer()
    {
        _service.Script.Always(Reply.CutBody(1000, 10));
        var host = Host();

        await FailsAsync(ErrorCode.Unavailable, () => host.Client().GetAsync("orders", Token));
    }

    [Fact]
    public async Task An_effect_is_reported_exactly_when_the_service_can_have_got_the_request()
    {
        var host = Host();

        var worked = host.Call();
        (await host.Client(worked).PostAsJsonAsync("orders", 1, Token)).Dispose();
        Assert.True(worked.Effects.Possible);

        _service.Script.Next(Reply.Drop());
        var lost = host.Call();
        await FailsAsync(ErrorCode.Unavailable, () => host.Client(lost).PostAsJsonAsync("orders", 1, Token));
        Assert.True(lost.Effects.Possible);

        // A port that is held and not listened on. The connection is refused, and no server of another test can take the port meanwhile.
        using var held = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        held.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var nobody = Host($"http://127.0.0.1:{((IPEndPoint)held.LocalEndPoint!).Port}/", null);
        var refused = nobody.Call();
        await FailsAsync(ErrorCode.Unavailable, () => nobody.Client(refused).PostAsJsonAsync("orders", 1, Token));
        Assert.False(refused.Effects.Possible);

        var question = host.Call().ForCheck();
        (await host.Client(question).PostAsJsonAsync("verify", 1, Token)).Dispose();
        Assert.False(question.Effects.Possible);

        // No connection within the time for one, as to a service whose network swallows everything. Nothing was sent.
        var silent = Host(new Uri("https://service.example.com/"), null, null, async (_, token) => { await Task.Delay(Timeout.Infinite, token); return []; }, null);
        var lonely = silent.Call();
        await FailsAsync(ErrorCode.Unavailable, () => silent.Client(lonely).PostAsJsonAsync("orders", 1, Token));
        Assert.False(lonely.Effects.Possible);
    }

    [Fact]
    public async Task A_read_only_operation_can_read_and_not_change()
    {
        var host = Host();
        var call = host.Call(readOnly: true);

        (await host.Client(call).GetAsync("orders", Token)).Dispose();
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Client(call).PostAsJsonAsync("orders", 1, Token));

        Assert.Equal("GET", Assert.Single(_service.Requests).Method);
        // The slot was given back.
        Assert.True(await SucceedsAsync(host));
    }

    [Fact]
    public async Task A_registered_question_is_a_read_although_it_is_sent_by_POST()
    {
        _service.Script.Next(Reply.Status(500), Reply.Drop());
        var host = Asking("versions", "v2/search?api-version=1");
        var call = host.Call(readOnly: true);

        using var answer = await host.Client(call).PostAsJsonAsync("versions", Enumerable.Range(1, 2), Token);
        using var search = await host.Client(call).PostAsJsonAsync("v2/search?api-version=1", 3, Token);

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (answer.StatusCode, search.StatusCode));
        // Repeated like GET, with the same body.
        Assert.Equal([("/versions", "[1,2]"), ("/versions", "[1,2]"), ("/versions", "[1,2]"), ("/v2/search?api-version=1", "3")], _service.Requests.Select(sent => (sent.Address, sent.Text)));
        Assert.False(call.Effects.Possible);
        // A stream is gone after the first time.
        _service.Script.Next(Reply.Busy(503, 0));
        await FailsAsync(ErrorCode.Unavailable, () => host.Client(call).PostAsync("versions", new StreamContent(new MemoryStream("4"u8.ToArray())), Token));
        Assert.Equal(5, _service.Requests.Count);
    }

    [Theory]
    [InlineData("POST", "orders")]
    [InlineData("POST", "")]
    [InlineData("POST", "Versions")]
    [InlineData("POST", "versions/")]
    [InlineData("POST", "versions/5")]
    [InlineData("POST", "versions5")]
    [InlineData("POST", "other/versions")]
    [InlineData("POST", "versions?delete=1")]
    [InlineData("POST", "versions?")]
    [InlineData("POST", "versions%3Fdelete=1")]
    [InlineData("POST", "versions%2F")]
    [InlineData("POST", "versions%20")]
    [InlineData("POST", "versions;a=1")]
    [InlineData("POST", "versions#part")]
    [InlineData("POST", "versions/../orders")]
    [InlineData("POST", "versions/%2e%2e/orders")]
    [InlineData("POST", "versions/%252e%252e/orders")]
    [InlineData("POST", "versions%5C..%5Corders")]
    [InlineData("POST", "//versions")]
    [InlineData("PUT", "versions")]
    [InlineData("PATCH", "versions")]
    [InlineData("DELETE", "versions")]
    public async Task Only_a_POST_to_exactly_the_registered_path_is_a_question(string method, string address)
    {
        var host = Asking("versions");
        var call = host.Call(readOnly: true);
        using var request = new HttpRequestMessage(new HttpMethod(method), address) { Content = JsonContent.Create(1) };

        var error = await Assert.ThrowsAnyAsync<Exception>(() => host.Client(call).SendAsync(request, Token));

        Assert.True(error is InvalidOperationException or PortaqorException { Code: ErrorCode.Failed }, error.ToString());
        Assert.Empty(_service.Requests);
    }

    /// <summary>.NET writes these in the plain form before anything is compared, so the service gets what was registered.</summary>
    [Theory]
    [InlineData("./versions")]
    [InlineData("other/../versions")]
    [InlineData("%76ersions")]
    public async Task Another_form_of_an_address_is_refused_or_sent_as_the_registered_one(string address)
    {
        var host = Asking("versions");
        try
        {
            using var _ = await host.Client(host.Call(readOnly: true)).PostAsJsonAsync(address, 1, Token);
        }
        catch (InvalidOperationException)
        {
            Assert.Empty(_service.Requests);
        }

        Assert.All(_service.Requests, sent => Assert.Equal("/versions", sent.Address));
    }

    [Fact]
    public async Task A_question_is_no_effect_of_an_operation_that_writes()
    {
        var host = Asking("versions");
        var asked = host.Call();
        _service.Script.Next(Reply.Drop(), Reply.Drop(), Reply.Drop());
        await FailsAsync(ErrorCode.Unavailable, () => host.Client(asked).PostAsJsonAsync("versions", 1, Token));
        Assert.False(asked.Effects.Possible);

        (await host.Client(asked).PostAsJsonAsync("orders", 1, Token)).Dispose();
        Assert.True(asked.Effects.Possible);
    }

    [Theory]
    [InlineData("versions", "/orders", false)]
    [InlineData("orders", "/versions", false)]
    // A signature in the query, for example.
    [InlineData("versions", "/versions?signature=1", true)]
    public async Task A_sign_in_handler_cannot_make_a_question_of_a_change_or_a_change_of_a_question(string address, string rewritten, bool works)
    {
        var host = Asking(
            ["versions"], ServiceSignIn.Handler<EditingHandler>(),
            services => services.AddTransient(_ => new EditingHandler(request => request.RequestUri = new Uri(request.RequestUri!, rewritten))));
        var call = host.Call(readOnly: true);

        if (works) (await host.Client(call).PostAsJsonAsync(address, 1, Token)).Dispose();
        else await Assert.ThrowsAsync<InvalidOperationException>(() => host.Client(call).PostAsJsonAsync(address, 1, Token));

        Assert.Equal(works ? [rewritten] : [], _service.Requests.Select(sent => sent.Address));
        Assert.False(call.Effects.Possible);
    }

    [Theory]
    [InlineData("GET", "versions", "/start-copy")]
    [InlineData("HEAD", "versions", "/start-copy/")]
    [InlineData("GET", "versions", "/start%252Dcopy")]
    [InlineData("POST", "versions?action=read", "/versions?action=write")]
    public async Task A_sign_in_handler_cannot_turn_a_read_into_a_registered_change(string method, string original, string rewritten)
    {
        using var host = new OutboundHost(_service.Url, ServiceSignIn.Handler<EditingHandler>(),
            add: services => services.AddTransient(_ => new EditingHandler(request => request.RequestUri = new Uri(request.RequestUri!, rewritten))),
            register: p => p.Service("erp").Asks("versions?action=read").Changes("start-copy"));
        var call = host.Call(readOnly: true);
        using var request = new HttpRequestMessage(new HttpMethod(method), original);

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Client(call).SendAsync(request, Token));
        Assert.Empty(_service.Requests);
        Assert.False(call.Effects.Possible);
    }

    [Theory]
    [InlineData("start-copy?id=1", false, true)]
    // The server may take these for the same path.
    [InlineData("Start%2Dcopy/?id=1", false, true)]
    [InlineData("start%252Dcopy?id=1", false, true)]
    [InlineData("orders", true, true)]
    [InlineData("start-copying", false, false)]
    [InlineData("orders", false, false)]
    public async Task A_GET_that_changes_something_is_sent_once(string address, bool isMarked, bool changes)
    {
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
        {
            foreach (var failure in new[] { Reply.Status(500), Reply.Busy(503, 0), Reply.Drop(), Reply.After(TimeSpan.FromMinutes(1)) })
            {
                var host = Changing("1");
                var call = host.Call();
                // The connection is used again. When it is lost then, .NET itself sends a request without a body a second time.
                (await host.Client(call).GetAsync("first", Token)).Dispose();
                var before = _service.Requests.Count;
                _service.Script.Next(failure);
                using var request = Request(method);

                var error = await Record.ExceptionAsync(async () => (await host.Client(call).SendAsync(request, Token)).Dispose());

                Assert.True(error is null or PortaqorException { Code: ErrorCode.Unavailable }, error?.ToString());
                Assert.Equal(changes ? 1 : 2, _service.Requests.Count - before);
                Assert.Equal(changes, call.Effects.Possible);
                _service.Script.Clear();
            }
        }

        // Nothing is sent in a read-only operation.
        var count = _service.Requests.Count;
        using var refused = Request(HttpMethod.Get);
        var reading = Changing("30").Client(Changing("30").Call(readOnly: true));
        if (changes) await Assert.ThrowsAsync<InvalidOperationException>(() => reading.SendAsync(refused, Token));
        else (await reading.SendAsync(refused, Token)).Dispose();
        Assert.Equal(changes ? 0 : 1, _service.Requests.Count - count);

        HttpRequestMessage Request(HttpMethod method)
        {
            var request = new HttpRequestMessage(method, address);
            return isMarked ? request.HasEffect() : request;
        }

        OutboundHost Changing(string seconds)
        {
            var host = new OutboundHost(_service.Url, register: p => p.Service("erp").Changes("start-copy"), settings: ("Timeout", $"00:00:{seconds}"));
            _used.Add(host);
            return host;
        }
    }

    [Fact]
    public async Task A_marked_GET_with_a_key_is_repeated_as_a_POST_is()
    {
        _service.Script.Next(Reply.Status(502));
        using var request = new HttpRequestMessage(HttpMethod.Get, "start-copy").HasEffect();
        request.Headers.Add("Idempotency-Key", "step-1");

        using var response = await Host().Client().SendAsync(request, Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, _service.Requests.Count);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("DELETE")]
    public async Task A_write_without_a_body_is_not_sent_again_on_a_new_connection(string method)
    {
        var client = Host().Client();
        (await client.GetAsync("first", Token)).Dispose();
        _service.Script.Next(Reply.Drop());
        using var request = new HttpRequestMessage(new HttpMethod(method), "orders/1");

        await FailsAsync(ErrorCode.Unavailable, () => client.SendAsync(request, Token));

        Assert.Equal(2, _service.Requests.Count);
    }

    [Fact]
    public async Task Nothing_leaves_through_a_closed_gate()
    {
        var host = Host();
        var call = host.Call();
        call.Gate.Close(new PortaqorException(ErrorCode.Denied, "Access ended."));

        await FailsAsync(ErrorCode.Denied, () => host.Client(call).GetAsync("orders", Token));

        Assert.Empty(_service.Requests);
    }

    [Fact]
    public async Task The_time_of_a_service_is_measured_and_a_cancellation_stays_one()
    {
        _service.Script.Next(Reply.After(TimeSpan.FromMilliseconds(200)), Reply.After(TimeSpan.FromMinutes(1)));
        var host = Host();
        var call = host.Call();
        (await host.Client(call).GetAsync("orders", Token)).Dispose();
        Assert.InRange(call.Timings[CallPart.Service], TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(5));

        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Client().GetAsync("orders", stop.Token));
    }

    [Fact]
    public void An_unknown_service_is_a_mistake_of_the_consumer() =>
        Assert.Throws<InvalidOperationException>(() => Host().Factory.CreateClient(Host().Call(), "unknown"));

    private static async Task<bool> SucceedsAsync(OutboundHost host)
    {
        try
        {
            using var response = await host.Client().GetAsync("free", Token);
            return response.IsSuccessStatusCode;
        }
        catch (PortaqorException)
        {
            return false;
        }
    }

    private static async Task<PortaqorException> FailsAsync<T>(ErrorCode code, Func<Task<T>> send)
    {
        var error = await Assert.ThrowsAsync<PortaqorException>(send);
        Assert.Equal(code, error.Code);
        return error;
    }

    private OutboundHost Asking(params string[] paths) => Asking(paths, null, null);

    private OutboundHost Asking(string[] paths, ServiceSignIn? signIn, Action<IServiceCollection>? add)
    {
        var host = new OutboundHost(_service.Url, signIn, add: add, register: p => p.Service("erp").Asks(paths));
        _used.Add(host);
        return host;
    }

    private OutboundHost Host(ServiceSignIn? signIn = null, params (string, string?)[] settings) => Host(_service.Url, signIn, null, null, null, settings);

    private OutboundHost Host(ServiceSignIn signIn, Action<IServiceCollection> add) => Host(_service.Url, signIn, null, null, add);

    private OutboundHost Host(string url, Func<string, string[]>? resolve, params (string, string?)[] settings) =>
        Host(new Uri(url), null, null, resolve is null ? null : (host, _) => Task.FromResult(resolve(host).Select(IPAddress.Parse).ToArray()), null, settings);

    private OutboundHost Host(
        Uri url, ServiceSignIn? signIn, TimeProvider? time, Func<string, CancellationToken, Task<IPAddress[]>>? resolve, Action<IServiceCollection>? add,
        params (string, string?)[] settings)
    {
        var host = new OutboundHost(url, signIn, time, resolve, add, null, settings);
        _used.Add(host);
        return host;
    }

    private sealed record OwnSecret(string Value);

    private sealed class CopyingHandler(Action<HttpRequestMessage>? edit = null) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var copy = new HttpRequestMessage(request.Method, request.RequestUri);
            copy.Headers.Add("Idempotency-Key", request.Headers.GetValues("Idempotency-Key"));
            edit?.Invoke(copy);
            return await base.SendAsync(copy, cancellationToken);
        }
    }

    private sealed class EditingHandler(Action<HttpRequestMessage> edit) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            edit(request);
            return base.SendAsync(request, cancellationToken);
        }
    }

    [Theory]
    [InlineData(200, null)]
    [InlineData(204, null)]
    [InlineData(302, "ends")]
    [InlineData(304, "ends")]
    [InlineData(400, "ends")]
    [InlineData(401, "ends")]
    [InlineData(403, "ends")]
    [InlineData(404, "ends")]
    [InlineData(408, "waits")]
    [InlineData(409, "ends")]
    [InlineData(413, "ends")]
    [InlineData(422, "ends")]
    [InlineData(425, "ends")]
    [InlineData(429, "waits")]
    [InlineData(500, "failure")]
    [InlineData(501, "ends")]
    [InlineData(502, "waits")]
    [InlineData(503, "waits")]
    [InlineData(504, "waits")]
    [InlineData(507, "failure")]
    public async Task The_status_of_an_answer_decides_what_it_means_for_the_work(int status, string? meaning)
    {
        _service.Script.Always(Reply.Status(status, status is 204 or 304 ? "" : "Order 4711 of Ada, see https://erp.example.com?key=s3cret", headers: [("Location", "/elsewhere?key=s3cret"), ("Retry-After", "7")]));
        // One slot: whoever leaves an answer open would block the next call.
        var host = Host(ServiceSignIn.None(), ("MaxParallel", "1"));

        for (var i = 0; i < 2; i++)
        {
            // A write is sent once, so nothing waits for a repetition here.
            async Task AskAsync()
            {
                var answer = await host.Client().PostAsync("orders?name=Ada", new StringContent("1"), Token);
                (answer.EnsureAccepted("Ship order")).Dispose();
            }

            var error = await Record.ExceptionAsync(AskAsync);

            Assert.Equal(meaning, error switch
            {
                null => null,
                PermanentJobException => "ends",
                PortaqorException { Code: ErrorCode.Unavailable, RetryAfter: { TotalSeconds: 7 } } => "waits",
                PortaqorException { Code: ErrorCode.Failed } => "failure",
                _ => error.ToString(),
            });
            if (error is null) continue;
            // Portaqor's own client reports the outage before the handler sees the answer.
            if (status is not (429 or 502 or 503 or 504)) Assert.Equal($"Ship order: the service answered {status}.", error.Message);
            foreach (var secret in (string[])["Ada", "4711", "s3cret", "example.com", "127.0.0.1", "elsewhere"]) Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_service_can_omit_call_logs_and_still_count_its_calls()
    {
        var host = Host(ServiceSignIn.None(), ("LogCalls", "false"));
        using var success = await host.Client().GetAsync("orders", Token);
        Assert.Equal(HttpStatusCode.OK, success.StatusCode);
        Assert.Equal(1, Assert.Single(host.Factory.Health()).Calls);
        Assert.DoesNotContain(host.Log.Lines, line => line.Contains("erp answered GET", StringComparison.Ordinal));
    }

    [Fact]
    public async Task One_line_in_the_log_for_each_call_never_shows_its_address()
    {
        foreach (var reply in (Reply[])[Reply.Busy(500, 0), Reply.Normal(), Reply.Status(404), Reply.Drop()]) _service.Script.Next(reply);
        var host = Host(ServiceSignIn.None());

        (await host.Client().GetAsync("contacts/ada%40example.com?key=s3cret", Token)).Dispose();
        (await host.Client().PostAsync("orders?key=s3cret", new StringContent("1"), Token)).Dispose();
        await FailsAsync(ErrorCode.Unavailable, () => host.Client().PostAsync("orders?key=s3cret", new StringContent("1"), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Client(host.Call(readOnly: true)).PostAsync("orders", null, Token));

        var lines = host.Log.Lines.Where(line => line.StartsWith("Information: The service erp ", StringComparison.Ordinal)).ToList();
        Assert.Collection(
            lines,
            line => Assert.Matches("^Information: The service erp answered GET with 200 after [0-9]+ ms.$", line),
            line => Assert.Matches("^Information: The service erp answered POST with 404 after [0-9]+ ms.$", line),
            line => Assert.Matches("^Information: The service erp gave no answer to POST within [0-9]+ ms.$", line));
        Assert.DoesNotContain("s3cret", string.Join('\n', host.Log.Lines), StringComparison.Ordinal);
        Assert.DoesNotContain("ada", string.Join('\n', lines), StringComparison.Ordinal);
    }

    private sealed class OwnHandler(OwnSecret secret) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Remove("X-Own");
            request.Headers.Add("X-Own", secret.Value);
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class LeadingHandler(Uri elsewhere) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = elsewhere;
            return base.SendAsync(request, cancellationToken);
        }
    }
}
