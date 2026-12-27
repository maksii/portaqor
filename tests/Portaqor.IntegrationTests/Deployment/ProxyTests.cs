using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Deployment;

/// <summary>The proxies of <c>deploy</c> with their real configuration, in a container of their own, in front of a host that does not answer.</summary>
public sealed class ProxyTests : IDisposable
{
    private const string Marked = "MARKED-QUERY-VALUE";

    private static readonly string Name = (Environment.GetEnvironmentVariable("PORTAQOR_TESTS_NAME") ?? "tests").ToLowerInvariant();

    private readonly string _container = $"pq-{Name}-proxy-{Guid.NewGuid().ToString("N")[..8]}";
    private readonly string _folder = Directory.CreateTempSubdirectory("pq-proxy-").FullName;

    public void Dispose()
    {
        Run("rm", "-f", "-v", _container);
        Directory.Delete(_folder, recursive: true);
    }

    /// <summary>
    /// A query can hold a sign-in code, or a token that somebody sent by mistake, and whoever reads the logs of a container would have it. Also
    /// in front of a host that fails, which nginx reports with the whole request.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task No_log_of_a_proxy_holds_a_query(bool isSingleHost)
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run, so there is no proxy.");
        var scheme = isSingleHost ? "https" : "http";
        await StartAsync(isSingleHost);

        var status = await AskAsync($"{scheme}://127.0.0.1:8443/admin/signin-oidc?code={Marked}&state={Marked}", "-H", $"Referer: {scheme}://x/?token={Marked}");

        Assert.Equal("502", status);
        var protocol = isSingleHost ? "HTTP/2.0" : "HTTP/1.1";
        var logs = await LogsAsync($"GET /admin/signin-oidc {protocol}\" 502");
        Assert.DoesNotContain(Marked, logs, StringComparison.Ordinal);
        if (!isSingleHost) return;
        // The template of compose.single-host.yml also serves IPv6 with the second file, and then sees who asks.
        Assert.Equal("502", await AskAsync($"https://[::1]:8443/over-ipv6?access_token={Marked}"));
        logs = await LogsAsync($"GET /over-ipv6 {protocol}\" 502");
        Assert.Contains("::1 [", logs, StringComparison.Ordinal);
        Assert.DoesNotContain(Marked, logs, StringComparison.Ordinal);
    }

    /// <summary>
    /// A browser opens about six connections to one server over HTTP/1.1, and each visible tab holds one with its stream. Over HTTP/2 all of a
    /// browser is one connection. The host still gets the Host header of the address.
    /// </summary>
    [Fact]
    public async Task The_proxy_of_one_host_speaks_HTTP_2_to_browsers()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run, so there is no proxy.");
        // A second server of the same nginx says what a host would get.
        var echo = Path.Combine(_folder, "echo.conf");
        await File.WriteAllTextAsync(
            echo, "server { listen 127.0.0.1:9000; location / { return 200 \"$http_host|$http_x_forwarded_proto|$server_protocol\"; } }\n", TestContext.Current.CancellationToken);
        await StartAsync(isSingleHost: true, host: echo);

        var answer = await Task.Run(
            () => Succeed(["exec", _container, "curl", "-sk", "--http2", "-w", "|%{http_version}", "https://127.0.0.1:8443/"]), TestContext.Current.CancellationToken);

        Assert.Equal("127.0.0.1:8443|https|HTTP/1.1|2", answer);
    }

    /// <summary>Reusing just a few connections still burns through local ports when calls arrive in bursts.</summary>
    [Fact]
    public async Task The_TLS_proxy_reuses_connections_to_the_host_without_reusing_request_headers()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run, so there is no proxy.");
        // The second server identifies the connection it received each request on. For the burst it answers gradually, so that
        // the proxy needs many connections to the host at once, even on a fast machine.
        var echo = Path.Combine(_folder, "echo.conf");
        await File.WriteAllTextAsync(echo, """
            limit_req_zone $binary_remote_addr zone=slow:1m rate=20r/s;
            server {
                listen 127.0.0.1:9000;
                location / { return 200 "$connection|$uri|$http_cookie|$http_x_caller|$http_x_forwarded_for\n"; }
                location /burst/ { limit_req zone=slow burst=120; empty_gif; }
            }
            """, TestContext.Current.CancellationToken);
        await StartAsync(isSingleHost: true, host: echo);

        const string Address = "https://127.0.0.1:8443";
        var answer = await Task.Run(() => Succeed([
            "exec", _container, "curl", "-fsk", "--http2", "-H", "Cookie: test=one", "-H", "X-Caller: one", "-H", "X-Forwarded-For: 192.0.2.1", $"{Address}/first",
            "--next", "-fsk", "--http2", "-H", "X-Caller: two", $"{Address}/second",
        ]), TestContext.Current.CancellationToken);
        var connection = answer.Split('|')[0];
        Assert.NotEmpty(connection);
        Assert.Equal($"{connection}|/first|test=one|one|127.0.0.1\n{connection}|/second||two|127.0.0.1", answer);

        var statuses = await Task.Run(() => Succeed([
            "exec", _container, "curl", "-sk", "--http2", "--parallel", "--parallel-max", "120", "-o", "/dev/null", "-w", "%{http_code}", $"{Address}/burst/[1-120]",
        ]), TestContext.Current.CancellationToken);
        Assert.Equal(string.Concat(Enumerable.Repeat("200", 120)), statuses);
        // The callers have gone. Count established sockets to 127.0.0.1:9000, excluding those in TIME_WAIT. Even if the two
        // workers split the burst evenly, a pool of 32 per worker could keep only 64 connections between them.
        var sockets = Succeed(["exec", _container, "cat", "/proc/net/tcp"]);
        var idle = sockets.Split('\n').Count(line => line.Contains(" 0100007F:2328 01 ", StringComparison.Ordinal));
        Assert.True(idle > 64, $"Only {idle} connections to the host were kept for the next burst.");
    }

    /// <summary>A refusal by the proxy has its own retry delay. A response from the host keeps the headers the host chose.</summary>
    [Fact]
    public async Task Only_the_address_limit_of_the_TLS_proxy_adds_a_retry_delay()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run, so there is no proxy.");
        // Exercise the production limit with two requests instead of opening 1,001 streams.
        var tls = Path.Combine(_folder, "tls.conf.template");
        var source = await File.ReadAllTextAsync(Repository.PathOf("deploy", "proxy", "tls.conf.template"), TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(tls, source.Replace("limit_conn per_address 1000;", "limit_conn per_address 1;", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var host = Path.Combine(_folder, "host.conf");
        await File.WriteAllTextAsync(host, $$"""
            server {
                listen 127.0.0.1:9000;
                location /limited {
                    add_header Retry-After 17 always;
                    add_header Set-Cookie "test=one" always;
                    add_header Access-Control-Allow-Origin "https://portal.example" always;
                    return 429;
                }
                location /busy { add_header Retry-After 3 always; return 503; }
                location /stream {
                    add_header X-Accel-Buffering no;
                    limit_rate_after 512;
                    limit_rate 1;
                    return 200 "{{new string('x', 1024)}}";
                }
                location / { return 204; }
            }
            """, TestContext.Current.CancellationToken);
        await StartAsync(isSingleHost: true, host: host, tlsTemplate: tls);

        const string Address = "https://127.0.0.1:8443";
        string[] Headers(string path) => Succeed(["exec", _container, "curl", "-sk", "--http2", "-D", "-", "-o", "/dev/null", Address + path])
            .Split('\n', StringSplitOptions.TrimEntries);
        static bool RetryAfter(string line) => line.StartsWith("retry-after:", StringComparison.OrdinalIgnoreCase);

        var limited = Headers("/limited");
        Assert.Equal("HTTP/2 429", limited[0]);
        Assert.Equal("retry-after: 17", Assert.Single(limited, RetryAfter));
        Assert.Contains("set-cookie: test=one", limited);
        Assert.Contains("access-control-allow-origin: https://portal.example", limited);
        var busy = Headers("/busy");
        Assert.Equal("HTTP/2 503", busy[0]);
        Assert.Equal("retry-after: 3", Assert.Single(busy, RetryAfter));
        Assert.DoesNotContain(Headers("/"), RetryAfter);

        // Wait for the first bytes so the stream is known to occupy the one slot.
        Succeed(["exec", "-d", _container, "curl", "-fskN", "-o", "/tmp/stream", Address + "/stream"]);
        await Eventually.TrueAsync(() => Run("exec", _container, "test", "-s", "/tmp/stream").Code == 0, TimeSpan.FromSeconds(15), "the held stream");
        var refused = Headers("/limited");
        Assert.Equal("HTTP/2 429", refused[0]);
        Assert.Equal("retry-after: 5", Assert.Single(refused, RetryAfter));
        Assert.DoesNotContain(refused, line => line.StartsWith("access-control-", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(refused, line => line.StartsWith("set-cookie:", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The host bounds what waits for a caller. A proxy that keeps a large answer for a slow caller, in memory or in a file, takes it from the
    /// host at once, and the host has no bound on it any more.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_proxy_keeps_no_file_for_an_answer_that_nobody_reads(bool isSingleHost)
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run, so there is no proxy.");
        // A second server of the same nginx stands for the host.
        var large = Path.Combine(_folder, "large.conf");
        await File.WriteAllTextAsync(
            large, "server { listen 127.0.0.1:9000; listen 127.0.0.1:9001; listen 127.0.0.1:9002; access_log off; location / { root /tmp; } }\n",
            TestContext.Current.CancellationToken);
        await StartAsync(isSingleHost, host: large);
        var address = $"{(isSingleHost ? "https" : "http")}://127.0.0.1:8443/large";
        Succeed(["exec", _container, "sh", "-c", "head -c 33554432 /dev/zero > /tmp/large && chmod 644 /tmp/large"]);

        // The pipe is never read, so curl stops reading.
        Succeed(["exec", "-d", _container, "sh", "-c", $"curl -sk {address} | sleep 120"]);
        await Task.Delay(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);

        // nginx removes the name of a temporary file as soon as it has opened it, so only its own open files show it.
        var open = Succeed(["exec", "-u", "nginx", _container, "sh", "-c", "ls -l /proc/[0-9]*/fd 2>/dev/null; true"]);
        Assert.Contains("socket:", open, StringComparison.Ordinal);
        Assert.DoesNotContain("proxy_temp", open, StringComparison.Ordinal);
    }

    private async Task StartAsync(bool isSingleHost, string? host = null, string? tlsTemplate = null)
    {
        var deploy = Repository.PathOf("deploy", "proxy");
        List<string> run = ["run", "-d", "--name", _container, "-e", "PROXY_PORT=8443"];
        if (isSingleHost)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            await File.WriteAllTextAsync(Path.Combine(_folder, "tls.crt"), certificate.ExportCertificatePem(), TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(_folder, "tls.key"), key.ExportPkcs8PrivateKeyPem(), TestContext.Current.CancellationToken);
            // The test host listens at port 9000. Without one, send requests to a closed port.
            var upstream = host is null ? "127.0.0.1:9" : "127.0.0.1:9000";
            run.AddRange([
                "-e", $"PROXY_UPSTREAM={upstream}", "-e", "PROXY_LISTEN_IPV6=listen [::]:8443 ssl;",
                "-v", $"{_folder}:/certificates:ro",
                "-v", $"{Path.Combine(deploy, "nginx.conf")}:/etc/nginx/nginx.conf:ro",
                "-v", $"{tlsTemplate ?? Path.Combine(deploy, "tls.conf.template")}:/etc/nginx/templates/default.conf.template:ro",
            ]);
        }
        else
        {
            run.AddRange(["-v", $"{Path.Combine(deploy, "default.conf.template")}:/etc/nginx/templates/default.conf.template:ro"]);
        }

        if (host is not null) run.AddRange(["-v", $"{host}:/etc/nginx/conf.d/host.conf:ro"]);
        Succeed([.. run, "nginx:1.29"]);
        var address = isSingleHost ? "https://127.0.0.1:8443/" : "http://127.0.0.1:8443/";
        await Eventually.TrueAsync(() => Run("exec", _container, "curl", "-sk", "-o", "/dev/null", address).Code == 0, TimeSpan.FromSeconds(60), "the proxy");
    }

    /// <returns>The status of the answer.</returns>
    private Task<string> AskAsync(string address, params string[] more) =>
        Task.Run(() => Succeed(["exec", _container, "curl", "-sk", "-g", "-o", "/dev/null", "-w", "%{http_code}", .. more, address]), TestContext.Current.CancellationToken);

    /// <summary>Everything that the proxy has written, once the line of the request is there.</summary>
    private async Task<string> LogsAsync(string expected)
    {
        var logs = "";
        await Eventually.PassesAsync(() =>
        {
            logs = Succeed(["logs", _container]);
            Assert.Contains(expected, logs, StringComparison.Ordinal);
            return Task.CompletedTask;
        });
        return logs;
    }

    private static string Succeed(string[] arguments)
    {
        var (code, output) = Run(arguments);
        Assert.True(code == 0, $"docker {string.Join(' ', arguments)} ended with {code}:\n{output}");
        return output.Trim();
    }

    private static (int Code, string Output) Run(params string[] arguments)
    {
        var start = new ProcessStartInfo("docker", arguments) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(TimeSpan.FromMinutes(3)), "docker did not end.");
        // The logs of a container come on both streams.
        return (process.ExitCode, output + errors.Result);
    }
}
