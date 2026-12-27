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
        await StartAsync(isSingleHost: true, upstream: "127.0.0.1:9000", "-v", $"{echo}:/etc/nginx/conf.d/echo.conf:ro");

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
        await StartAsync(isSingleHost: true, upstream: "127.0.0.1:9000", "-v", $"{echo}:/etc/nginx/conf.d/echo.conf:ro");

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
        await StartAsync(isSingleHost, upstream: "127.0.0.1:9000", "-v", $"{large}:/etc/nginx/conf.d/large.conf:ro");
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

    private async Task StartAsync(bool isSingleHost, string upstream = "127.0.0.1:9", params string[] more)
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
            // Nothing listens at port 9, so every request fails behind the proxy, unless a test says another place.
            run.AddRange([
                "-e", $"PROXY_UPSTREAM={upstream}", "-e", "PROXY_LISTEN_IPV6=listen [::]:8443 ssl;",
                "-v", $"{_folder}:/certificates:ro",
                "-v", $"{Path.Combine(deploy, "nginx.conf")}:/etc/nginx/nginx.conf:ro",
                "-v", $"{Path.Combine(deploy, "tls.conf.template")}:/etc/nginx/templates/default.conf.template:ro",
            ]);
        }
        else
        {
            run.AddRange(["-v", $"{Path.Combine(deploy, "default.conf.template")}:/etc/nginx/templates/default.conf.template:ro"]);
        }

        Succeed([.. run, .. more, "nginx:1.29"]);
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
