using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Admin;
using Portaqor.Configuration;
using Portaqor.Scry;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Admin;

/// <summary>
/// Chromium and WebKit in Playwright's image, with the version and the packages that the browser client has locked. The names of the sites are invented; the
/// browser finds all of them on this machine.
/// </summary>
public sealed class ChromiumFixture : IAsyncLifetime
{
    private readonly Lazy<Task<IContainer>> _container = new(StartAsync);

    /// <summary>The screenshots, in a folder that git ignores.</summary>
    private static string Shots => Repository.PathOf(".portaqor", "staff-page");

    /// <summary>Runs one check of <c>staff.mjs</c>.</summary>
    internal async Task RunAsync(string check, object world)
    {
        var container = await _container.Value;
        var result = await container.ExecAsync(["node", "/tests/Portaqor.IntegrationTests/Admin/browser/staff.mjs", check, JsonSerializer.Serialize(world, JsonSerializerOptions.Web)], TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0, $"{result.Stdout}\n{result.Stderr}");
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_container.IsValueCreated && _container.Value.IsCompletedSuccessfully) await (await _container.Value).DisposeAsync();
    }

    private static async Task<IContainer> StartAsync()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run, so there is no browser.");
        var modules = Repository.PathOf("src", "client", "node_modules");
        if (!Directory.Exists(Path.Combine(modules, "playwright-core"))) Requirement.Missing("Run 'npm ci' in src/client first. The browser tests use the Playwright that is locked there.");
        var version = JsonElement.Parse(await File.ReadAllTextAsync(Path.Combine(modules, "playwright-core", "package.json"))).GetProperty("version").GetString();
        Directory.CreateDirectory(Shots);
        var builder = new ContainerBuilder($"mcr.microsoft.com/playwright:v{version}-noble").WithName($"pq-admin-browser-{Guid.NewGuid():N}"[..30])
            .WithBindMount(modules, "/node_modules", AccessMode.ReadOnly)
            .WithBindMount(Repository.PathOf("tests", "Portaqor.IntegrationTests", "Admin", "browser"), "/tests/Portaqor.IntegrationTests/Admin/browser", AccessMode.ReadOnly)
            .WithBindMount(Repository.PathOf("tests", "browser", "reflow.mjs"), "/tests/browser/reflow.mjs", AccessMode.ReadOnly)
            .WithBindMount(Shots, "/shots")
            .WithExtraHost("host.docker.internal", "host-gateway")
            .WithExtraHost("staff.example.test", "host-gateway")
            .WithExtraHost("login.example.test", "host-gateway")
            .WithCreateParameterModifier(container => (container.HostConfig!.NanoCPUs, container.HostConfig.Init) = (2_000_000_000, true))
            .WithEntrypoint("sleep").WithCommand("infinity");
        // A folder with axe.min.js adds an accessibility scan. axe-core is not a part of this repository, because of its licence.
        if (Environment.GetEnvironmentVariable("PORTAQOR_TESTS_AXE") is { Length: > 0 } axe) builder = builder.WithBindMount(axe, "/axe", AccessMode.ReadOnly);
        var container = builder.Build();
        await container.StartAsync();
        return container;
    }
}

public sealed class StaffBrowserTests(PostgresFixture postgres, ChromiumFixture chromium) : IClassFixture<ChromiumFixture>
{
    [Fact]
    public Task Every_page_fits_in_light_and_dark_and_from_320_pixels() => RunAsync("look", StaffSite.Ana);

    [Fact]
    public Task Staff_find_a_request_by_its_reference_and_search_the_audit() => RunAsync("find", StaffSite.Vik);

    [Fact]
    public Task Staff_see_jobs_messages_and_connections() => RunAsync("see", StaffSite.Vik);

    [Fact]
    public Task The_dashboard_follows_job_changes_without_interrupting_reading_and_stops_at_sign_out() => RunAsync("dashboard", StaffSite.Ana);

    [Fact]
    public Task Times_of_the_repeated_hour_differ_and_a_period_is_local_in_the_form_and_UTC_in_the_address() => RunAsync("time", StaffSite.Vik, prepare: site => site.Source.ExecuteAsync(
        """
        INSERT INTO portaqor.audit_entry (id, environment, site, originator_kind, operation, reference, intended_at, due_at, outcome, outcome_at)
        SELECT ('01900000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'main', 'customers', 'visitor', 'operation case.update', 'T1ME-000' || n, at, at, 'succeeded', at
          FROM (SELECT n, timestamptz '2026-10-24 23:30Z' + n * interval '1 hour' AS at FROM generate_series(0, 3) n) t
        """));

    [Fact]
    public Task Staff_change_things_with_the_keyboard_after_a_question() => RunAsync("change", StaffSite.Ana, async site =>
    {
        Assert.Equal("cancelled", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Queued));
        Assert.Equal("queued", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Failed));
        Assert.Equal(1, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE originator_name = 'nightly' AND state = 'queued'"));
        Assert.Equal(1, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE resubmitted_from = $1 AND state = 'queued'", StoredWorld.Succeeded));
        Assert.Equal(0, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.staff_session WHERE object_id <> $1", StoredWorld.Colleague));
    });

    [Fact]
    public Task An_export_becomes_a_file_and_the_list_stays_open() => RunAsync("export", StaffSite.Ana, async site =>
        Assert.Equal(2, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.audit_entry WHERE operation = 'staff problem.export' AND detail::text LIKE '%INC-7%'")));

    [Fact]
    public Task WebKit_signs_in_and_submits_a_fresh_job_over_https() => RunAsync("webkit", StaffSite.Ana, async site =>
    {
        Assert.Equal(1, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE resubmitted_from = $1 AND state = 'queued'", StoredWorld.Succeeded));
        Assert.Equal("succeeded", (await site.Source.AuditAsync("job.resubmit")).Outcome);
    });

    [Fact]
    public Task Another_website_changes_and_reads_nothing() => RunAsync("forged", StaffSite.Ana, async site =>
    {
        Assert.Equal("queued", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Queued));
        Assert.Equal(0, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.audit_entry WHERE originator_kind = 'staff' AND operation <> 'staff sign_in'"));
    });

    [Fact]
    public Task Markup_of_others_stays_text_and_content_stays_hidden() => RunAsync("markup", StaffSite.Ana);

    private async Task RunAsync(string check, Person person, Func<StaffSite, Task>? verify = null, Func<StaffSite, Task>? prepare = null)
    {
        using var certificate = Certificate();
        // The browser runs in a container. Docker Desktop leads it to the loopback address, and Docker on Linux to that of the bridge.
        var address = OperatingSystem.IsLinux() ? IPAddress.Any : IPAddress.Loopback;
        await using var others = Others(certificate, address);
        await others.StartAsync(TestContext.Current.CancellationToken);
        // The settings need the port before the product starts. It is taken here already, so that no other test gets it meanwhile.
        using var taken = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        taken.Bind(new IPEndPoint(address, 0));
        var (port, otherPort) = (((IPEndPoint)taken.LocalEndPoint!).Port, new Uri(others.Urls.Single()).Port);
        var publicUrl = new Uri($"https://staff.example.test:{port}/");
        await using var site = await StaffSite.StartAsync(
            postgres,
            settings: check == "time" ? new Dictionary<string, string?> { ["Portaqor:Retention:Audit"] = "3650.00:00:00" } : null,
            publicUrl: publicUrl,
            startProvider: () => FakeIdentityProvider.StartAsync(certificate, address, "login.example.test"),
            services: services =>
            {
                services.Configure<KestrelServerOptions>(kestrel => kestrel.Listen(address, port, listen => listen.UseHttps(certificate)));
                services.Configure<SocketTransportOptions>(transport => transport.CreateBoundListenSocket = endpoint =>
                    endpoint is IPEndPoint wanted && wanted.Port == port ? taken : SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint));
                services.Configure<OpenIdConnectOptions>(StaffSignIn.Scheme, options => options.BackchannelHttpHandler = Backchannel(certificate));
                if (check == "look") services.AddSingleton(provider => History(provider.GetRequiredService<SiteRegistry>()));
            });
        await StoredWorld.AddAsync(site.Source, site.Product.Services);
        if (prepare is not null) await prepare(site);
        // Keep the host machine's name out of screenshots. Heartbeats update only the health and time.
        if (check == "look")
            await Eventually.PassesAsync(async () => Assert.Equal(1, await site.Source.ExecuteAsync("UPDATE portaqor.instance SET name = 'api-1' WHERE 'Api' = ANY(roles)")));
        site.Provider.Person = person;

        await chromium.RunAsync(check, new
        {
            Staff = publicUrl.GetLeftPart(UriPartial.Authority),
            Login = new Uri(site.Provider.Authority).GetLeftPart(UriPartial.Authority),
            Foreign = $"https://www.elsewhere.example:{otherPort}",
            Sister = $"https://portal.example.test:{otherPort}",
            Pages = StaffPageTests.Addresses(site).ToDictionary(page => page.Replace("/admin", "", StringComparison.Ordinal).Trim('/').Split('?')[0] switch
            {
                "" => "overview",
                var job when job.StartsWith("jobs/", StringComparison.Ordinal) => "job",
                "reference" when page.Contains("FA1K", StringComparison.Ordinal) => "reference-job",
                "reference" when page.Contains("DEN1", StringComparison.Ordinal) => "reference-request",
                var name => name,
            }),
            StoredWorld.Contact, StoredWorld.Queued, StoredWorld.Failed, StoredWorld.Succeeded, StoredWorld.Running, StoredWorld.Sending, StoredWorld.Markup, StoredWorld.Payload, StoredWorld.Trace,
        });
        if (verify is not null) await verify(site);
    }

    /// <summary>Exercise the full chart in the layout and accessibility checks without waiting half an hour.</summary>
    private static DashboardActivity History(SiteRegistry sites)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(-29));
        var history = new DashboardActivity(sites, clock);
        var site = Assert.Single(sites.Sites);
        var part = TimeSpan.FromMilliseconds(10);
        foreach (var count in new[] { 4, 8, 11, 6, 15, 7, 11, 12, 8, 13, 17, 15, 20, 10, 9, 3, 0, 5, 6, 17, 20, 18, 12, 10, 15, 14, 17, 13, 9, 12 })
        {
            for (var i = 0; i < count; i++)
                history.Record(site, i switch { 10 => 403, 16 => 503, _ => 200 },
                    new CallParts(part * (i + 3), default, part, part, i % 2 == 0 ? part : default, default));
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        return history;
    }

    /// <summary>The website of somebody else: an empty page without any policy.</summary>
    private static WebApplication Others(X509Certificate2 certificate, IPAddress address)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(address, 0, listen => listen.UseHttps(certificate)));
        var app = builder.Build();
        app.Run(http =>
        {
            http.Response.ContentType = "text/html";
            return http.Response.WriteAsync("<!DOCTYPE html><title>Elsewhere</title><body></body>");
        });
        return app;
    }

    /// <summary>The product finds the name of the provider on this machine too, and trusts this one certificate.</summary>
    private static SocketsHttpHandler Backchannel(X509Certificate2 certificate) => new()
    {
        UseProxy = false,
        ConnectCallback = async (context, cancellationToken) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        },
        SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, found, _, _) => found?.GetCertHashString() == certificate.GetCertHashString() },
    };

    private static X509Certificate2 Certificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=example.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Windows cannot use a key for TLS that exists only in memory.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
    }
}
