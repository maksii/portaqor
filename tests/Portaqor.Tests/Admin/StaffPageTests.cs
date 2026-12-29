using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Portaqor.Admin;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.TestKit;

namespace Portaqor.Tests.Admin;

public sealed class StaffPageTests
{
    private static readonly (string, string?)[] Settings =
    [
        ("Portaqor:Admin:PublicUrl", "https://backend.example.com"), ("Portaqor:Admin:TenantId", "7e0a0000-0000-4000-8000-000000000001"), ("Portaqor:Admin:ClientId", "staff"),
        ("Portaqor:Admin:ClientSecret", "secret"),
    ];

    [Fact]
    public void Text_from_outside_never_becomes_markup()
    {
        const string hostile = "\"><script>alert('1')</script>&amp;`{{x}}";
        Assert.Equal(
            """<b title="&quot;&gt;&lt;script&gt;alert(&#x27;1&#x27;)&lt;/script&gt;&amp;amp;`{{x}}">&quot;&gt;&lt;script&gt;alert(&#x27;1&#x27;)&lt;/script&gt;&amp;amp;`{{x}}</b>""",
            Html.Of($"""<b title="{hostile}">{hostile}</b>""").ToString());
        // Finished parts are not encoded a second time, and letters of other scripts stay readable.
        Assert.Equal("<p><i>&lt;Zürich 東京 Київ&gt;</i></p>", Html.Of($"<p>{Html.Of($"<i>{"<Zürich 東京 Київ>"}</i>")}</p>").ToString());
        Assert.Equal("", Html.Of($"{(string?)null}{default(Html)}").ToString());
    }

    [Theory]
    [InlineData("/admin", "/admin")]
    [InlineData("/admin/jobs?state=failed&type=webhook%3Aerp", "/admin/jobs?state=failed&type=webhook%3Aerp")]
    [InlineData("/admin?x=1", "/admin?x=1")]
    [InlineData(null, "/admin")]
    [InlineData("", "/admin")]
    [InlineData("/", "/admin")]
    [InlineData("admin/jobs", "/admin")]
    [InlineData("/Admin/jobs", "/admin")]
    [InlineData("/administrator", "/admin")]
    [InlineData("//evil.example/admin", "/admin")]
    [InlineData("https://evil.example/admin", "/admin")]
    [InlineData("/admin//evil.example", "/admin")]
    [InlineData("/admin/..//evil.example", "/admin")]
    [InlineData("/admin/\\evil.example", "/admin")]
    [InlineData("/admin/\tjobs", "/admin")]
    [InlineData("/admin/\r\nLocation: x", "/admin")]
    [InlineData("/admin/\u202Ejobs", "/admin")]
    public void After_the_sign_in_people_come_back_to_this_page_only(string? path, string expected) => Assert.Equal(expected, StaffSignIn.ReturnPath(path));

    [Theory]
    [InlineData("7F3K-92AB", "7F3K-92AB")]
    [InlineData(" 7f3k 92ab ", "7F3K-92AB")]
    [InlineData("oil0-1234", "0110-1234")]
    [InlineData("something else", "something else")]
    [InlineData(null, null)]
    public void A_reference_is_found_however_it_was_typed(string? typed, string? expected) => Assert.Equal(expected, ListRequest.Normalize(typed));

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(20L * 1024 * 1024 * 1024, "20 GB")]
    public void Sizes_are_short(long bytes, string expected) => Assert.Equal(expected, Parts.Size(bytes));

    [Theory]
    [InlineData(-5, "0 ms")]
    [InlineData(850, "850 ms")]
    [InlineData(59_940, "59.9 s")]
    [InlineData(61_000, "1 min 1 s")]
    [InlineData(7_260_000, "2 h 1 min")]
    [InlineData(180_000_000, "2 d 2 h")]
    public void Durations_are_short(long milliseconds, string expected) => Assert.Equal(expected, Parts.Duration(TimeSpan.FromMilliseconds(milliseconds)));

    [Theory]
    [InlineData("Portaqor:Admin:PublicUrl", null, "Portaqor:Admin:PublicUrl")]
    [InlineData("Portaqor:Admin:PublicUrl", "https://backend.example.com/base", "Portaqor:Admin:PublicUrl")]
    [InlineData("Portaqor:Admin:TenantId", null, "Portaqor:Admin:TenantId")]
    [InlineData("Portaqor:Admin:TenantId", "common", "Portaqor:Admin:TenantId")]
    [InlineData("Portaqor:Admin:TenantId", "00000000-0000-0000-0000-000000000000", "Portaqor:Admin:TenantId")]
    [InlineData("Portaqor:Admin:Scopes:0", "profile", "Portaqor:Admin:Scopes")]
    [InlineData("Portaqor:Admin:Scopes", "openid-other", "Portaqor:Admin:Scopes")]
    [InlineData("Portaqor:Admin:ClientId", null, "Portaqor:Admin:ClientId")]
    [InlineData("Portaqor:Admin:ClientSecret", null, "Portaqor:Admin:ClientSecret")]
    [InlineData("Portaqor:Admin:Certificate:File", "staff.pem", "Portaqor:Admin:ClientSecret")]
    [InlineData("Portaqor:Admin:AdminRoleId", "Portaqor Admin", "Portaqor:Admin:AdminRoleId")]
    [InlineData("Portaqor:Admin:ViewerRoleId", "118ea55b-5771-454f-9682-987143a58de5", "Portaqor:Admin:AdminRoleId")]
    [InlineData("Portaqor:Admin:TelemetryUrl", "javascript:alert(1)", "Portaqor:Admin:TelemetryUrl")]
    [InlineData("Portaqor:Admin:TelemetryUrl", "https://staff:secret@logs.example.com/{trace}", "Portaqor:Admin:TelemetryUrl")]
    [InlineData("Portaqor:Admin:DisabledActions:0", "job.secret", "Portaqor:Admin:DisabledActions")]
    [InlineData("Portaqor:Admin:ViewerPages", "wrong", "Portaqor:Admin:ViewerPages")]
    [InlineData("Portaqor:Diagnostics:MaxDetailHours", "25", "Portaqor:Diagnostics:MaxDetailHours")]
    [InlineData("Portaqor:Admin:DataLists", "wrong", "Portaqor:Admin:DataLists")]
    [InlineData("Portaqor:Admin:ExportRows", "10001", "Portaqor:Admin:ExportRows")]
    [InlineData("Portaqor:Admin:DataPageSize", "501", "Portaqor:Admin:DataPageSize")]
    [InlineData("Portaqor:Admin:SessionLifetime", "09:00:00", "Portaqor:Admin:SessionLifetime")]
    [InlineData("Portaqor:Admin:RoleCache", "00:05:01", "Portaqor:Admin:RoleCache")]
    [InlineData("Portaqor:Admin:OfflineRoleAge", "01:00:01", "Portaqor:Admin:OfflineRoleAge")]
    [InlineData("Portaqor:Startup:GracePeriod", "00:01:31", "Portaqor:Startup:GracePeriod")]
    [InlineData("Portaqor:Diagnostics:OmitNetwork", "wrong", "Portaqor:Diagnostics:OmitNetwork")]
    [InlineData("Portaqor:Admin:Typo", "x", "Portaqor:Admin:Typo")]
    public void A_sign_in_that_is_not_complete_stops_the_start(string key, string? value, string named)
    {
        var problem = TestModel.OneProblem(portaqor => portaqor.AddAdmin(), changes: [.. Settings, (key, value)]);
        Assert.Contains(named, problem, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void An_explicit_empty_data_allowlist_exposes_nothing()
    {
        Assert.Empty(Create(("Portaqor:Admin:DataLists", "")).Admin!.DataLists);
    }

    [Fact]
    public void The_staff_page_accepts_custom_scopes_and_telemetry_search_links()
    {
        var admin = Create(("Portaqor:Admin:Scopes", "openid profile other"), ("Portaqor:Admin:TelemetryUrl", "https://logs.example.com/?trace={trace}")).Admin!;
        Assert.Equal("openid profile other", Assert.Single(admin.Scopes));
        Assert.Equal("https://logs.example.com/?trace={trace}", admin.TelemetryUrl);
    }

    [Fact]
    public void The_two_roles_are_those_of_the_solution_unless_the_settings_say_otherwise()
    {
        var admin = Create().Admin!;
        Assert.Equal((AdminSettings.AdminRole, AdminSettings.ViewerRole), (admin.AdminRoleId, admin.ViewerRoleId));
        Assert.Equal("https://login.microsoftonline.com/7e0a0000-0000-4000-8000-000000000001/v2.0", admin.Authority.AbsoluteUri);

        var other = Guid.NewGuid();
        Assert.Equal(other, Create(("Portaqor:Admin:AdminRoleId", other.ToString("D"))).Admin!.AdminRoleId);
    }

    [Theory]
    [InlineData(400, null, null)]
    [InlineData(20, null, "ends on")]
    [InlineData(-1, null, "ended on")]
    public async Task The_end_of_the_certificate_is_known_before_somebody_signs_in(int days, string? error, string? warning)
    {
        using var folder = new Folder();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var certificate = folder.Write("staff.pem", time.GetUtcNow().AddDays(days));

        var report = await CheckAsync(folder, time);

        Assert.Equal(error is null ? 0 : 1, report.Errors.Count);
        Assert.Equal(warning is null ? 0 : 1, report.Warnings.Count);
        Assert.Contains((error ?? warning) ?? "", string.Concat([.. report.Errors, .. report.Warnings]), StringComparison.Ordinal);
    }

    [Fact]
    public void Staff_are_warned_about_the_certificate_while_the_service_runs()
    {
        using var folder = new Folder();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var first = folder.Write("staff.pem", time.GetUtcNow().AddDays(40));
        var notices = new Notices(NullLogger<Notices>.Instance);
        var watch = new StaffCertificateWatch(Create(("Portaqor:Admin:ClientSecret", null), ("Portaqor:Admin:Certificate:File", "staff.pem")), folder, time, notices);

        watch.Look();
        Assert.Empty(notices.Current);

        time.Advance(TimeSpan.FromDays(11));
        watch.Look();
        Assert.Contains("ends on", Assert.Single(notices.Current).Text, StringComparison.Ordinal);

        time.Advance(TimeSpan.FromDays(30));
        watch.Look();
        Assert.Contains("ended on", Assert.Single(notices.Current).Text, StringComparison.Ordinal);

        // Replaced files count without a restart.
        using var second = folder.Write("staff.pem", time.GetUtcNow().AddDays(200));
        watch.Look();
        Assert.Empty(notices.Current);
    }

    [Fact]
    public async Task A_certificate_that_cannot_be_read_stops_the_start_without_its_content()
    {
        using var folder = new Folder();
        Assert.Contains("Portaqor:Admin:Certificate", Assert.Single((await CheckAsync(folder, TimeProvider.System)).Errors), StringComparison.Ordinal);

        await File.WriteAllTextAsync(Path.Combine(folder.ContentRootPath, "staff.pem"), "-----BEGIN CERTIFICATE-----\nCONTENT\n-----END CERTIFICATE-----", TestContext.Current.CancellationToken);
        Assert.DoesNotContain("CONTENT", Assert.Single((await CheckAsync(folder, TimeProvider.System)).Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_certificate_signs_a_statement_for_one_address_and_five_minutes()
    {
        using var folder = new Folder();
        using var certificate = folder.Write("staff.pem", DateTimeOffset.UtcNow.AddDays(90));
        const string address = "https://login.example.com/token";

        var statement = new JsonWebToken(StaffCertificate.Sign(certificate, "staff", address, DateTimeOffset.UtcNow));

        Assert.Equal(("PS256", "staff", "staff", address), (statement.Alg, statement.Issuer, statement.Subject, Assert.Single(statement.Audiences)));
        Assert.Equal(TimeSpan.FromMinutes(5), statement.ValidTo - statement.ValidFrom);
        Assert.NotEqual(statement.Id, new JsonWebToken(StaffCertificate.Sign(certificate, "staff", address, DateTimeOffset.UtcNow)).Id);
        Assert.Equal(Base64UrlEncoder.Encode(certificate.GetCertHash(HashAlgorithmName.SHA256)), statement.GetHeaderValue<string>("x5t#S256"));
    }

    private static PortaqorSettings Create(params (string, string?)[] changes) => TestModel.Create(portaqor => portaqor.AddAdmin(), changes: [.. Settings, .. changes]).Require().Settings;

    private static async Task<StartupReport> CheckAsync(Folder folder, TimeProvider time)
    {
        var report = new StartupReport();
        var settings = Create(("Portaqor:Admin:ClientSecret", null), ("Portaqor:Admin:Certificate:File", "staff.pem"));
        await new StaffCertificateCheck(settings, folder, time).CheckAsync(report, TestContext.Current.CancellationToken);
        return report;
    }

    /// <summary>The folder of a host.</summary>
    private sealed class Folder : IHostEnvironment, IDisposable
    {
        public string EnvironmentName { get; set; } = Environments.Production;

        public string ApplicationName { get; set; } = "tests";

        public string ContentRootPath { get; set; } = Directory.CreateTempSubdirectory("portaqor-staff-").FullName;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        /// <summary>A certificate with its key in one file.</summary>
        public X509Certificate2 Write(string name, DateTimeOffset end)
        {
            using var key = RSA.Create(2048);
            var certificate = new CertificateRequest("CN=staff", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(end.AddDays(-500), end);
            File.WriteAllText(Path.Combine(ContentRootPath, name), $"{certificate.ExportCertificatePem()}\n{key.ExportPkcs8PrivateKeyPem()}");
            return certificate;
        }

        public void Dispose() => Directory.Delete(ContentRootPath, recursive: true);
    }
}
