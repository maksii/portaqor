using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Portaqor.Hosting;
using Portaqor.Scry;
using Portaqor.Sigil;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.PageCalls.PageWorld;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>What every page call passes before anybody looks at its content.</summary>
public sealed class EdgeTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public sealed record Echoed(string Text);

    public sealed record Empty;

    private static void Register(PortaqorBuilder p)
    {
        p.AdditionalInformation("page", 40, "[a-z/]+");
        p.Operation<Echoed, Echoed>("echo").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly()
            .Handle((context, input, _) => Task.FromResult(new Echoed($"{input.Text}{context.Information.GetValueOrDefault("page")}")));
        p.Operation<Echoed, Echoed>("small").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Limits(bodyKb: 1, perMinute: 3)
            .Handle((_, input, _) => Task.FromResult(input));
        p.Operation<Empty, Empty>("partners.only").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().OnSites("partners")
            .Handle((_, input, _) => Task.FromResult(input));
        p.Job<Empty, Empty>("quiet").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, input, _) => Task.FromResult(input));
    }

    private Task<PageWorld> StartAsync(Dictionary<string, string?>? settings = null) => PageWorld.StartAsync(postgres, Register, settings, sites: 2);

    private static HttpRequestMessage Request(HttpMethod method, string address, params (string Name, string? Value)[] headers)
    {
        var request = new HttpRequestMessage(method, address);
        if (method == HttpMethod.Post) request.Content = new StringContent("""{"text":"x"}""", new MediaTypeHeaderValue("application/json"));
        foreach (var (name, value) in headers)
        {
            request.Headers.Remove(name);
            if (value is not null) request.Headers.TryAddWithoutValidation(name, value);
        }

        return request;
    }

    /// <summary>A client without the usual headers, so that a test can leave one out.</summary>
    private static async Task<PageAnswer> SendAsync(PageWorld world, HttpRequestMessage request)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = world.First.Url };
        using (request) return await PageAnswer.ReadAsync(await client.SendAsync(request, Token));
    }

    private static (string, string?)[] Usual(PageWorld world, params (string Name, string? Value)[] changes)
    {
        var headers = new Dictionary<string, string?>
        {
            ["Origin"] = Origin(world), ["Portaqor-Client"] = "1.0.0", ["Authorization"] = $"Bearer {world.Site().Portal.Token(Ada)}",
        };
        foreach (var (name, value) in changes) headers[name] = value;
        return [.. headers.Select(header => (header.Key, header.Value))];
    }

    private static string Origin(PageWorld world) => world.Site().Portal.Url.GetLeftPart(UriPartial.Authority);

    private static string Header(PageAnswer answer, string name) =>
        answer.Headers.TryGetValues(name, out var values) || answer.ContentHeaders.TryGetValues(name, out values) ? string.Join(", ", values) : "";

    [Fact]
    public async Task Every_refusal_has_its_status_code_and_field()
    {
        await using var world = await StartAsync();
        const string Echo = "/v1/customers/operations/echo";
        var token = world.Site().Portal.Token(Ada);
        var origin = Origin(world);
        (string Name, string Address, (string, string?)[] Changes, string Outcome, string? Field)[] cases =
        [
            ("all is well", Echo, [], "200", null),
            // Site, origin, own header.
            ("unknown site", "/v1/nobody/operations/echo", [], "403 denied", null),
            ("site in capitals", "/v1/Customers/operations/echo", [], "403 denied", null),
            ("no site", "/v1", [], "403 denied", null),
            ("other host", Echo, [("Origin", "https://evil.example.test")], "403 denied", null),
            ("other scheme", Echo, [("Origin", origin.Replace("http:", "https:", StringComparison.Ordinal))], "403 denied", null),
            ("other port", Echo, [("Origin", "http://127.0.0.1:1")], "403 denied", null),
            ("suffix", Echo, [("Origin", $"{origin}.evil.example.test")], "403 denied", null),
            ("origin of the other site", Echo, [("Origin", world.Site("partners").Portal.Url.GetLeftPart(UriPartial.Authority))], "403 denied", null),
            ("null origin", Echo, [("Origin", "null")], "403 denied", null),
            ("no origin, as a program", Echo, [("Origin", null)], "200", null),
            ("no origin, same address", Echo, [("Origin", null), ("Sec-Fetch-Site", "same-origin")], "200", null),
            ("no origin, other website", Echo, [("Origin", null), ("Sec-Fetch-Site", "cross-site")], "403 denied", null),
            ("no origin, other subdomain", Echo, [("Origin", null), ("Sec-Fetch-Site", "same-site")], "403 denied", null),
            ("no client header", Echo, [("Portaqor-Client", null)], "400 invalid", "Portaqor-Client"),
            // Header parsing includes synthetic versions. ComposeTests tests the published 1.0.0 client itself.
            ("previous release", Echo, [("Portaqor-Client", "1.0.0")], "200", null),
            ("synthetic patch on the previous line", Echo, [("Portaqor-Client", "1.0.7")], "200", null),
            ("release candidate", Echo, [("Portaqor-Client", "1.1.0-rc.2")], "200", null),
            ("current client", Echo, [("Portaqor-Client", "1.1.0")], "200", null),
            ("correction of this client", Echo, [("Portaqor-Client", "1.1.7")], "200", null),
            ("unsupported synthetic prerelease", Echo, [("Portaqor-Client", "0.0.0-test.1")], "400 invalid", "Portaqor-Client"),
            ("older client", Echo, [("Portaqor-Client", "0.8.3")], "400 invalid", "Portaqor-Client"),
            ("newer client", Echo, [("Portaqor-Client", "1.2.0")], "400 invalid", "Portaqor-Client"),
            ("nonsense client", Echo, [("Portaqor-Client", "1.0")], "400 invalid", "Portaqor-Client"),
            ("long client", Echo, [("Portaqor-Client", $"1.0.0-{new string('a', 32)}")], "400 invalid", "Portaqor-Client"),
            // Sign-in. A token counts in one place only.
            ("no token", Echo, [("Authorization", null)], "401 sign_in", null),
            ("other form of sign-in", Echo, [("Authorization", "Basic YTpi")], "401 sign_in", null),
            ("token without its form", Echo, [("Authorization", token)], "401 sign_in", null),
            ("token of the other site", Echo, [("Authorization", $"Bearer {world.Site("partners").Portal.Token(Ada)}")], "401 sign_in", null),
            ("token in the address", $"{Echo}?access_token={token}", [("Authorization", null)], "400 invalid", "$"),
            ("token in the address and in the header", $"{Echo}?token={token}", [], "400 invalid", "$"),
            ("token in a cookie", Echo, [("Authorization", null), ("Cookie", $"token={token}")], "401 sign_in", null),
            ("token and job key", Echo, [("Portaqor-Job-Key", NewKey())], "400 invalid", "Portaqor-Job-Key"),
            ("job key alone", Echo, [("Authorization", null), ("Portaqor-Job-Key", NewKey())], "401 sign_in", null),
            // Names. Without a token nobody learns which exist.
            ("unknown operation", "/v1/customers/operations/none", [], "403 denied", null),
            ("unknown operation without a token", "/v1/customers/operations/none", [("Authorization", null)], "401 sign_in", null),
            ("operation of the other site", "/v1/customers/operations/partners.only", [], "403 denied", null),
            ("job that pages cannot start", "/v1/customers/jobs/quiet", [], "403 denied", null),
            ("unknown job", "/v1/customers/jobs/none", [], "403 denied", null),
            ("unknown address", "/v1/customers/something/else", [], "403 denied", null),
            ("unknown address without a token", "/v1/customers/something/else", [("Authorization", null)], "401 sign_in", null),
            // Additional information.
            ("declared information", Echo, [("Portaqor-Info", """{"page":"/home"}""")], "200", null),
            ("undeclared information", Echo, [("Portaqor-Info", """{"other":"/home"}""")], "400 invalid", "Portaqor-Info"),
            ("information in a wrong form", Echo, [("Portaqor-Info", """{"page":"HOME"}""")], "400 invalid", "Portaqor-Info"),
            ("long information", Echo, [("Portaqor-Info", $$"""{"page":"{{new string('a', 41)}}"}""")], "400 invalid", "Portaqor-Info"),
            ("control character in information", Echo, [("Portaqor-Info", """{"page":"a\u0007"}""")], "400 invalid", "Portaqor-Info"),
            ("information twice", Echo, [("Portaqor-Info", """{"page":"a","page":"b"}""")], "400 invalid", "Portaqor-Info"),
            ("information with a number", Echo, [("Portaqor-Info", """{"page":7}""")], "400 invalid", "Portaqor-Info"),
            ("information as a list", Echo, [("Portaqor-Info", "[]")], "400 invalid", "Portaqor-Info"),
            ("text after the information", Echo, [("Portaqor-Info", """{"page":"a"} x""")], "400 invalid", "Portaqor-Info"),
            ("information over 2 KB", Echo, [("Portaqor-Info", $$"""{"page":"{{new string('a', 2048)}}"}""")], "400 invalid", "Portaqor-Info"),
        ];

        foreach (var (name, address, changes, outcome, field) in cases)
        {
            var answer = await SendAsync(world, Request(HttpMethod.Post, address, Usual(world, changes)));

            Assert.True(outcome == answer.Outcome, $"{name}: {answer.Outcome} {answer.Text}");
            // Not cached, not guessed, and never for another website.
            Assert.Equal("no-store", Header(answer, "Cache-Control"));
            Assert.Equal("nosniff", Header(answer, "X-Content-Type-Options"));
            Assert.Equal("same-origin", Header(answer, "Cross-Origin-Resource-Policy"));
            Assert.Equal("no-referrer", Header(answer, "Referrer-Policy"));
            Assert.Equal("Origin", Header(answer, "Vary"));
            Assert.Equal("", Header(answer, "Server"));
            Assert.Equal("", Header(answer, "Access-Control-Allow-Credentials"));
            if (outcome == "200") continue;
            Assert.Equal("application/problem+json", Header(answer, "Content-Type"));
            string[] members = field is null ? ["type", "title", "status", "code", "reference"] : ["type", "title", "status", "code", "reference", "errors"];
            Assert.Equal(members, answer.Json.EnumerateObject().Select(member => member.Name));
            Assert.Equal("about:blank", answer.Json.GetProperty("type").GetString());
            Assert.Equal(answer.Status, answer.Json.GetProperty("status").GetInt32());
            Assert.Matches("^[0-9A-Z]{4}-[0-9A-Z]{4}$", answer.Reference);
            if (field is not null) Assert.Equal(field, answer.Json.GetProperty("errors").EnumerateObject().Single().Name);
        }

        // Every refusal is known to staff by its reference, once, and none was asked about in Dataverse.
        Assert.Equal(cases.Count(one => one.Outcome != "200"), world.Journal.Refusals.Count + world.Journal.Calls.Count(call => call.Status != 200));
        Assert.Equal(cases.Count(one => one.Outcome == "200"), world.Access.Questions);
        Assert.DoesNotContain(token, world.Logs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_preflight_opens_the_door_only_for_listed_origins()
    {
        await using var world = await StartAsync();
        (string, string?)[] asked = [("Access-Control-Request-Method", "POST"), ("Access-Control-Request-Headers", "authorization,portaqor-client")];

        // Also for the routes of other modules and for names that do not exist.
        foreach (var address in new[] { "/v1/customers/operations/echo", "/v1/customers/jobs/x/cancel", "/v1/customers/events", "/v1/customers/none" })
        {
            var open = await SendAsync(world, Request(HttpMethod.Options, address, [("Origin", Origin(world)), .. asked]));
            Assert.Equal(204, open.Status);
            Assert.Equal(Origin(world), Header(open, "Access-Control-Allow-Origin"));
            Assert.Equal("GET, POST", Header(open, "Access-Control-Allow-Methods"));
            Assert.Equal("authorization, content-type, idempotency-key, portaqor-client, portaqor-job-key, portaqor-info", Header(open, "Access-Control-Allow-Headers"));
            Assert.Equal("7200", Header(open, "Access-Control-Max-Age"));
            Assert.Equal("Origin", Header(open, "Vary"));
            Assert.Equal("", Header(open, "Access-Control-Allow-Credentials"));
        }

        var foreign = await SendAsync(world, Request(HttpMethod.Options, "/v1/customers/operations/echo", [("Origin", "https://evil.example.test"), .. asked]));
        var unknown = await SendAsync(world, Request(HttpMethod.Options, "/v1/nobody/operations/echo", [("Origin", "https://evil.example.test"), .. asked]));
        Assert.Equal((204, 204), (foreign.Status, unknown.Status));
        Assert.DoesNotContain(foreign.Headers, header => header.Key.StartsWith("Access-Control", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(Names(foreign), Names(unknown));

        // The page can read an error, and only the page of a listed origin.
        var error = await SendAsync(world, Request(HttpMethod.Post, "/v1/customers/operations/none", Usual(world)));
        Assert.Equal(Origin(world), Header(error, "Access-Control-Allow-Origin"));
        Assert.Equal("Retry-After, Content-Disposition", Header(error, "Access-Control-Expose-Headers"));
        var refused = await SendAsync(world, Request(HttpMethod.Post, "/v1/customers/operations/echo", Usual(world, ("Origin", "https://evil.example.test"))));
        Assert.Equal("", Header(refused, "Access-Control-Allow-Origin"));

        static string Names(PageAnswer answer) => string.Join('\n', answer.Headers.Where(header => header.Key != "Date").Select(header => $"{header.Key}: {string.Join(',', header.Value)}").Order());
    }

    [Fact]
    public async Task Every_hostile_token_gets_the_same_answer_and_its_own_reason_in_the_journal()
    {
        await using var world = await StartAsync();
        var bodies = new HashSet<string>();
        var hostile = world.Site().Portal.HostileTokens(new PortalContact(Ada));
        // A line break and nothing at all cannot be written into the header.
        var sendable = hostile.Where(token => token.Text.Length > 0 && !token.Text.Contains('\n', StringComparison.Ordinal)).ToList();
        foreach (var token in sendable)
        {
            var answer = await SendAsync(world, Request(HttpMethod.Post, "/v1/customers/operations/echo", Usual(world, ("Authorization", $"Bearer {token.Text}"))));
            Assert.True(answer.Outcome == "401 sign_in", $"{token.Name}: {answer.Outcome}");
            bodies.Add(answer.Text.Replace(answer.Reference, "", StringComparison.Ordinal));
        }

        Assert.Single(bodies);
        Assert.Equal(sendable.Count, world.Journal.Refusals.Count);
        Assert.All(world.Journal.Refusals, refusal => Assert.True(refusal.Reason is RefusalReason.Token && Enum.TryParse<TokenFailure>(refusal.Detail, out _), refusal.Detail));
        Assert.Equal(Enum.GetValues<TokenFailure>().Except([TokenFailure.KeyEnded]).Order(), world.Journal.Refusals.Select(refusal => Enum.Parse<TokenFailure>(refusal.Detail!)).Distinct().Order());
        // Neither a token nor a part of one that is long enough to be recognized.
        var logs = world.Logs;
        foreach (var part in sendable.SelectMany(token => token.Text.Split('.').Append(token.Text)).Where(part => part.Length > 20)) Assert.DoesNotContain(part, logs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refusal_comes_before_the_body_is_read()
    {
        await using var world = await StartAsync();
        var origin = Origin(world);
        var token = world.Site().Portal.Token(Ada);

        // The body is announced and never sent.
        Assert.StartsWith("HTTP/1.1 400", await FirstLineAsync("echo", $"Origin: {origin}\r\nContent-Length: 1000000"), StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 403", await FirstLineAsync("echo", "Portaqor-Client: 1.0.0\r\nOrigin: https://evil.example.test\r\nContent-Length: 1000000"), StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 401", await FirstLineAsync("echo", $"Portaqor-Client: 1.0.0\r\nOrigin: {origin}\r\nTransfer-Encoding: chunked"), StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 413", await FirstLineAsync("small", $"Portaqor-Client: 1.0.0\r\nOrigin: {origin}\r\nAuthorization: Bearer {token}\r\nContent-Length: 1025"), StringComparison.Ordinal);

        async Task<string> FirstLineAsync(string operation, string headers)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            using var socket = new TcpClient();
            await socket.ConnectAsync(IPAddress.Loopback, world.First.Url.Port, limit.Token);
            var stream = socket.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST /v1/customers/operations/{operation} HTTP/1.1\r\nHost: x\r\nContent-Type: application/json\r\n{headers}\r\n\r\n"), limit.Token);
            using var reader = new StreamReader(stream);
            return (await reader.ReadLineAsync(limit.Token))!;
        }
    }

    [Fact]
    public async Task Only_json_within_the_limit_is_accepted()
    {
        await using var world = await StartAsync();
        foreach (var (type, status) in new[]
        {
            ("application/json", 200), ("application/json; charset=utf-8", 200), ("APPLICATION/JSON;charset=\"UTF-8\"", 200),
            ("application/json; charset=utf-16", 415), ("application/json; version=1", 415), ("text/plain", 415), ("text/json", 415), ("application/x-www-form-urlencoded", 415),
            ("multipart/form-data", 415), ("multipart/form-data; boundary=x", 415), ("multipart/mixed; boundary=x", 415), ("", 415), ("nonsense", 415),
        })
        {
            var answer = await world.RunAsync(Guid.NewGuid(), "echo", """{"text":"x"}""", change: request =>
            {
                request.Content!.Headers.Remove("Content-Type");
                if (type.Length > 0) request.Content.Headers.TryAddWithoutValidation("Content-Type", type);
            });
            Assert.True(answer.Status == status, $"{type}: {answer.Outcome}");
            if (status == 415) Assert.Equal("wrong_type", answer.Code);
        }

        // One byte below, at and above the limit, with and without a length.
        foreach (var isChunked in new[] { false, true })
        {
            foreach (var (length, outcome) in new[] { (1023, "200"), (1024, "200"), (1025, "413 too_large"), (100_000, "413 too_large") })
            {
                var body = $$"""{"text":"{{new string('a', length - 11)}}"}""";
                Assert.Equal(length, body.Length);
                var answer = await world.RunAsync(Guid.NewGuid(), "small", body, change: request => request.Headers.TransferEncodingChunked = isChunked);
                Assert.True(answer.Outcome == outcome, $"{length}, chunked {isChunked}: {answer.Outcome}");
            }
        }
    }

    [Fact]
    public async Task A_contact_has_a_limit_for_each_operation()
    {
        await using var world = await StartAsync(new() { ["Portaqor:Limits:PerMinute"] = "5" });

        Assert.Equal(["200", "200", "200", "429 limited"], await CallsAsync(Ada, "small", 4));
        Assert.Equal(["200", "200", "200", "200", "200", "429 limited"], await CallsAsync(Ada, "echo", 6));
        Assert.Equal(["200"], await CallsAsync(Ben, "small", 1));
        Assert.Equal(["200"], await CallsAsync(Ada, "small", 1, "partners"));
        var refused = await world.RunAsync(Ada, "small", new Echoed("x"));
        Assert.InRange(refused.RetryAfter!.Value, 1, 120);
        // Invented names share one count, or a page could fill the memory of the limiter.
        var unknown = new List<string>();
        for (var i = 0; i < 6; i++) unknown.Add((await world.RunAsync(Ben, $"none{i}", new Empty())).Outcome);
        Assert.Equal([.. Enumerable.Repeat("403 denied", 5), "429 limited"], unknown);

        async Task<List<string>> CallsAsync(Guid contact, string operation, int count, string site = "customers")
        {
            var outcomes = new List<string>();
            for (var i = 0; i < count; i++) outcomes.Add((await world.RunAsync(contact, operation, new Echoed("x"), site: site)).Outcome);
            return outcomes;
        }
    }

    [Fact]
    public async Task Information_reaches_the_handler_only_when_it_is_declared()
    {
        await using var world = await StartAsync();

        var accepted = await world.RunAsync(Ada, "echo", new Echoed("from "), change: request => request.Headers.Add("Portaqor-Info", """{"page":"/ho\u006de"}"""));
        var refused = await world.RunAsync(Ada, "echo", new Echoed("from "), change: request => request.Headers.Add("Portaqor-Info", """{"page":"/home","more":"x"}"""));

        Assert.Equal("from /home", accepted.Json.GetProperty("text").GetString());
        Assert.Equal("400 invalid", refused.Outcome);
        Assert.Equal(1, world.Access.Questions);
    }

    [Fact]
    public async Task Only_a_configured_proxy_is_believed_about_the_address()
    {
        const string Forged = "203.0.113.9";
        await using (var direct = await StartAsync())
        {
            await direct.RunAsync(null, "echo", new Empty(), change: request => request.Headers.Add("X-Forwarded-For", Forged));
            Assert.Equal(IPAddress.Loopback, direct.Journal.Refusals.Single().Address!.MapToIPv4());
        }

        // Another proxy than the one that calls.
        await using (var unknown = await StartAsync(new() { ["Portaqor:Proxy:None"] = null, ["Portaqor:Proxy:KnownProxies:0"] = "192.0.2.1" }))
        {
            await unknown.RunAsync(null, "echo", new Empty(), change: request => request.Headers.Add("X-Forwarded-For", Forged));
            Assert.Equal(IPAddress.Loopback, unknown.Journal.Refusals.Single().Address!.MapToIPv4());
        }

        await using var world = await StartAsync(new()
        {
            ["Portaqor:Proxy:None"] = null, ["Portaqor:Proxy:KnownNetworks:0"] = "127.0.0.0/8", ["Portaqor:Proxy:KnownProxies:0"] = "192.0.2.1", ["Portaqor:Proxy:ForwardLimit"] = "2",
        });
        foreach (var (header, address) in new[]
        {
            ("198.51.100.7", "198.51.100.7"),
            // Written by the visitor himself, left of what the proxy has added.
            ($"{Forged}, 198.51.100.7", "198.51.100.7"),
            ($"{Forged}, 198.51.100.7, 192.0.2.1", "198.51.100.7"),
            // The third step is beyond the limit, although it came through known proxies.
            ($"{Forged}, 192.0.2.1, 192.0.2.1", "192.0.2.1"),
            ("2001:db8::17", "2001:db8::17"),
        })
        {
            world.Journal.Refusals.Clear();
            await world.RunAsync(null, "echo", new Empty(), change: request => request.Headers.Add("X-Forwarded-For", header));
            Assert.Equal(address, world.Journal.Refusals.Single().Address!.ToString());
        }
    }

    [Fact]
    public async Task The_setting_that_believes_every_proxy_stops_the_start()
    {
        var error = await Assert.ThrowsAsync<PortaqorStartupException>(() => StartAsync(new() { ["ForwardedHeaders_Enabled"] = "true" }));

        Assert.Contains("ASPNETCORE_FORWARDEDHEADERS_ENABLED", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_token_in_the_address_is_in_no_span_and_no_log()
    {
        await using var world = await StartAsync();
        var token = world.Site().Portal.Token(Ada);
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            // The servers of other tests in this process make spans too.
            ActivityStopped = span =>
            {
                if (span.GetTagItem("server.port") is not int port || port != world.First.Url.Port) return;
                lock (spans) spans.Add(span);
            },
        };
        ActivitySource.AddActivityListener(listener);

        // Also outside /v1, where nobody refuses it.
        await SendAsync(world, Request(HttpMethod.Get, $"/v1/customers/jobs/1?access_token={token}"));
        await SendAsync(world, Request(HttpMethod.Get, $"/health/live?access_token={token}"));
        // The authorization code of a staff sign-in, and the key that a sender puts into the address by mistake. A host exports spans as they are.
        await SendAsync(world, Request(HttpMethod.Get, $"/admin/signin-oidc?code={token}&state={token}"));
        await SendAsync(world, Request(HttpMethod.Post, $"/v1/hooks/erp/order-changed?key={token}"));

        await Eventually.TrueAsync(() =>
        {
            lock (spans) return spans.Count >= 4;
        });
        lock (spans)
        {
            // The web server hides the values by itself unless a host switches that off. Without the tag that makes no difference.
            Assert.Equal(["/admin/signin-oidc", "/health/live", "/v1/customers/jobs/1", "/v1/hooks/erp/order-changed"], spans.Select(span => span.GetTagItem("url.path")).Order());
            Assert.DoesNotContain(spans, span => span.GetTagItem("url.query") is not null);
            Assert.DoesNotContain(token, string.Join('\n', spans.SelectMany(span => span.TagObjects.Select(tag => $"{tag.Key}={tag.Value}").Append(span.DisplayName))), StringComparison.Ordinal);
        }
        Assert.DoesNotContain(token, world.Logs, StringComparison.Ordinal);
    }
}
