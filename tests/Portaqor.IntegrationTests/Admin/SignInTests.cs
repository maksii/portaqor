using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.WebUtilities;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Admin;

public sealed class SignInTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_person_comes_back_to_the_page_that_was_asked_for()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        site.Provider.Person = StaffSite.Ana;
        var browser = site.Browser();

        var (status, address, text) = await browser.OpenAsync("/admin/jobs?state=failed&type=webhook%3Aerp");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("/admin/jobs?state=failed&type=webhook%3Aerp", address.PathAndQuery);
        Assert.Contains("Ana Admin", text, StringComparison.Ordinal);
        Assert.Contains("Administrator", text, StringComparison.Ordinal);
        // Whatever name the request used, the provider gets the configured address.
        Assert.Equal("https://staff.example.test/admin/signin-oidc", site.Provider.LastRequest!["redirect_uri"]);
        Assert.Equal("query", site.Provider.LastRequest["response_mode"].FirstOrDefault() ?? "query");
        Assert.DoesNotContain("select_account", site.Provider.LastRequest["prompt"].ToString(), StringComparison.Ordinal);
        Assert.Equal(1, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.staff_session"));
    }

    [Fact]
    public async Task The_cookie_is_a_random_key_that_only_this_host_gets_and_no_script_reads()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var browser = await site.SignInAsync(StaffSite.Ana);

        var cookie = browser.SetCookies.Last(header => header.StartsWith("__Host-portaqor-staff=", StringComparison.Ordinal));
        var parts = cookie.Split("; ").Skip(1).Select(part => part.ToLowerInvariant()).Order(StringComparer.Ordinal);
        Assert.Equal(["httponly", "path=/", "samesite=lax", "secure"], parts);
        Assert.Equal(32, WebEncoders.Base64UrlDecode(browser.Session!).Length);
        Assert.Equal(SHA256.HashData(WebEncoders.Base64UrlDecode(browser.Session!)), await site.Source.ScalarAsync<byte[]>("SELECT key_hash FROM portaqor.staff_session"));
        Assert.All(browser.SetCookies, header => Assert.Contains("secure", header, StringComparison.OrdinalIgnoreCase));
        Assert.True(await site.Source.ScalarAsync<bool>("SELECT expires_at = created_at + interval '8 hours' FROM portaqor.staff_session"));

        // Used all day, it ends all the same.
        await site.Source.ExecuteAsync("UPDATE portaqor.staff_session SET created_at = created_at - interval '479 minutes', expires_at = expires_at - interval '479 minutes'");
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/admin")).StatusCode);
        await site.Source.ExecuteAsync("UPDATE portaqor.staff_session SET created_at = created_at - interval '1 minute', expires_at = expires_at - interval '1 minute'");
        var ended = await browser.GetAsync("/admin");
        Assert.Equal((HttpStatusCode.Redirect, "https://staff.example.test/admin/sign-in?return=%2Fadmin"), (ended.StatusCode, ended.Headers.Location!.OriginalString));
        Assert.Equal((HttpStatusCode.Unauthorized, "Your session has ended. Sign in again."), await browser.PostAsync("/admin/api/sign-out"));
    }

    [Fact]
    public async Task Changing_the_staff_tenant_invalidates_existing_sessions()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var browser = await site.SignInAsync(StaffSite.Ana);
        await site.Source.ExecuteAsync("UPDATE portaqor.staff_session SET tenant_id = $1", Guid.NewGuid());

        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/admin")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsync("/admin/api/sign-out")).Status);
        Assert.Equal(1, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.staff_session"));
    }

    [Fact]
    public async Task Signing_out_while_the_role_is_checked_ends_access_to_the_page()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var other = site.Browser();
        other.Session = browser.Session;
        await site.Source.AgeRoleAsync(TimeSpan.FromMinutes(6));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        site.Dataverse.Faults.Add(Fault.Until(resume.Task), request =>
            (request.Table == "systemuser" || request.Parts.Any(part => part.Table == "systemuser")) && started.TrySetResult(), times: 1);

        var page = browser.GetAsync("/admin");
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Equal(HttpStatusCode.OK, (await other.PostAsync("/admin/api/sign-out")).Status);
        }
        finally
        {
            resume.SetResult();
        }

        Assert.Equal(HttpStatusCode.Redirect, (await page).StatusCode);
    }

    [Fact]
    public async Task A_new_sign_in_replaces_the_session_and_signing_out_ends_it_everywhere()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var first = browser.Session;
        await browser.OpenAsync("/admin/sign-in");
        Assert.NotEqual(first, browser.Session);
        Assert.Equal(1, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.staff_session"));

        await using var second = await site.Product.StartAnotherAsync();
        var other = site.Browser(second);
        other.Session = browser.Session;
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("/admin")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync("/admin/api/sign-out")).Status);
        Assert.Null(browser.Session);
        Assert.Equal(HttpStatusCode.Redirect, (await other.GetAsync("/admin")).StatusCode);
        Assert.Contains("Your session here has ended", (await browser.OpenAsync("/admin/signed-out")).Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://evil.example/")]
    [InlineData("//evil.example/")]
    [InlineData("/admin//evil.example")]
    [InlineData("/admin/\\evil.example")]
    [InlineData("/administrator")]
    [InlineData("/v1/customers/jobs")]
    [InlineData("/admin/\r\nSet-Cookie: a=b")]
    [InlineData("/admin/../v1/customers/jobs")]
    [InlineData("/admin/./../v1/customers/jobs")]
    [InlineData("/admin/..")]
    [InlineData("/admin/%2e%2e/v1/customers/jobs")]
    [InlineData("/admin/%2E./v1/customers/jobs")]
    [InlineData("/admin/.%2e/v1/customers/jobs")]
    [InlineData("/admin/%252e%252e/v1/customers/jobs")]
    [InlineData("/admin/..%2fv1/customers/jobs")]
    [InlineData("/admin/..%252fv1/customers/jobs")]
    [InlineData("/admin/..\\v1\\customers\\jobs")]
    [InlineData("/admin/%2e%2e%5cv1/customers/jobs")]
    [InlineData("/admin/jobs/../../v1/customers/jobs?state=running")]
    public async Task Nobody_is_sent_to_another_address(string address)
    {
        await using var site = await StaffSite.StartAsync(postgres);
        site.Provider.Person = StaffSite.Vik;

        var (status, end, _) = await site.Browser().OpenAsync($"/admin/sign-in?return={Uri.EscapeDataString(address)}");

        Assert.Equal((HttpStatusCode.OK, "/admin"), (status, end.PathAndQuery));
    }

    [Fact]
    public async Task Without_an_enabled_user_and_a_role_nobody_comes_in()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        // No role, and no user at all. The names prove nothing.
        await RefusedAsync(StaffSite.Nora);
        await RefusedAsync(new Person(Guid.NewGuid(), StaffSite.Ana.Name));

        var user = site.Dataverse.Rows("systemuser").Single(row => row["azureactivedirectoryobjectid"] is Guid id && id == StaffSite.Ana.ObjectId);
        site.Dataverse.Update("systemuser", user.Id, new { isdisabled = true });
        await RefusedAsync(StaffSite.Ana);
        site.Dataverse.Update("systemuser", user.Id, new { isdisabled = false });
        await site.SignInAsync(StaffSite.Ana);
        // The user was never made by asking for it.
        Assert.Equal(1, site.Dataverse.Rows("systemuser").Count(row => row["azureactivedirectoryobjectid"] is Guid id && id == StaffSite.Ana.ObjectId));

        async Task RefusedAsync(Person person)
        {
            site.Provider.Person = person;
            var browser = site.Browser();
            var (status, _, text) = await browser.OpenAsync("/admin");
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Contains("No access", text, StringComparison.Ordinal);
            Assert.Null(browser.Session);
            Assert.Equal(0, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.staff_session"));
        }
    }

    [Fact]
    public async Task Roles_count_through_a_team_and_by_the_root_role_and_never_by_name()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var team = new Person(Guid.NewGuid(), "Timo Team");
        site.Dataverse.Team("Administrators", [site.Dataverse.User(team.Name, team.ObjectId)], site.Dataverse.Role("Portaqor Admin"));
        await site.SignInAsync(team);

        // Dataverse copies a role into every business unit.
        var copy = site.Dataverse.AddRole("Portaqor Viewer in the south");
        site.Dataverse.Update("role", copy.Id, new { parentrootroleid = Portaqor.Configuration.AdminSettings.ViewerRole });
        var south = new Person(Guid.NewGuid(), "Sue South");
        site.Dataverse.User(south.Name, south.ObjectId, copy);
        Assert.Contains("Viewer", (await (await site.SignInAsync(south)).OpenAsync("/admin")).Text, StringComparison.Ordinal);

        var foreign = new Person(Guid.NewGuid(), "Fay Foreign");
        site.Dataverse.User(foreign.Name, foreign.ObjectId, site.Dataverse.AddRole("Portaqor Admin ", Guid.NewGuid()));
        site.Provider.Person = foreign;
        Assert.Equal(HttpStatusCode.Forbidden, (await site.Browser().OpenAsync("/admin")).Status);
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("no tenant")]
    [InlineData("no object ID")]
    [InlineData("nonce")]
    [InlineData("audience")]
    [InlineData("issuer")]
    [InlineData("expired")]
    [InlineData("key")]
    public async Task A_wrong_token_is_refused_without_a_reason_on_the_page(string wrong)
    {
        await using var site = await StaffSite.StartAsync(postgres);
        site.Provider.Person = StaffSite.Ana;
        using var other = RSA.Create(2048);
        site.Provider.Change = claims =>
        {
            switch (wrong)
            {
                case "tenant": claims["tid"] = Guid.NewGuid().ToString("D"); break;
                case "no tenant": claims.Remove("tid"); break;
                case "no object ID": claims.Remove("oid"); break;
                case "nonce": claims["nonce"] = "another"; break;
                case "audience": claims["aud"] = Guid.NewGuid().ToString("D"); break;
                case "issuer": claims["iss"] = "https://login.example.test/v2.0"; break;
                case "expired": (claims["nbf"], claims["iat"], claims["exp"]) = (1_700_000_000L, 1_700_000_000L, 1_700_003_600L); break;
                default: site.Provider.WrongKey = other; break;
            }
        };

        var browser = site.Browser();
        var (status, _, text) = await browser.OpenAsync("/admin");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("Sign-in failed", text, StringComparison.Ordinal);
        Assert.Null(browser.Session);
        Assert.Equal(0, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.staff_session"));
        Assert.Contains(site.Product.Logs.Entries, entry => entry.Contains("A staff sign-in failed", StringComparison.Ordinal));
        AssertNothingSecretIsLogged(site);
    }

    [Fact]
    public async Task An_answer_counts_once_and_only_in_the_browser_that_asked()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        site.Provider.Person = StaffSite.Ana;
        var browser = site.Browser();
        var begin = await browser.GetAsync("/admin/sign-in");
        var back = await browser.GetAsync(begin.Headers.Location!.OriginalString);
        var callback = back.Headers.Location!.PathAndQuery;

        // Somebody sends this link to a colleague, who would then work in a foreign session.
        var stranger = site.Browser();
        Assert.Equal(HttpStatusCode.BadRequest, (await stranger.GetAsync(callback)).StatusCode);
        Assert.Null(stranger.Session);

        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync(callback)).StatusCode);
        Assert.NotNull(browser.Session);
        Assert.Equal(HttpStatusCode.BadRequest, (await site.Browser().GetAsync(callback)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await site.Browser().GetAsync("/admin/signin-oidc")).StatusCode);
        AssertNothingSecretIsLogged(site);
    }

    [Fact]
    public async Task A_person_who_refuses_at_the_provider_gets_a_page()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var (status, _, text) = await site.Browser().OpenAsync("/admin");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("Try again", text, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.Redirect, (await site.Browser().GetAsync("/admin/sign-in?another")).StatusCode);
        await site.Browser().OpenAsync("/admin/sign-in?another");
        Assert.Equal("select_account", site.Provider.LastRequest!["prompt"]);
    }

    /// <summary>The text of the address is anybody's: a carriage return in it must not draw a line of its own in a terminal.</summary>
    [Fact]
    public async Task What_the_provider_says_about_a_failure_stays_in_one_line_of_the_log()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        site.Provider.Person = StaffSite.Ana;
        var browser = site.Browser();
        var begin = await browser.GetAsync("/admin/sign-in");
        var state = QueryHelpers.ParseQuery(begin.Headers.Location!.Query)["state"].ToString();

        await browser.GetAsync(QueryHelpers.AddQueryString("/admin/signin-oidc", new Dictionary<string, string?> { ["state"] = state, ["error"] = "access_denied", ["error_description"] = "x\rforged\nforged" }));

        var entry = Assert.Single(site.Product.Logs.Entries, line => line.Contains("A staff sign-in failed", StringComparison.Ordinal));
        Assert.Contains("x\\nforged\\nforged", entry, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_certificate_proves_the_page_in_place_of_a_secret()
    {
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=staff page", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90));
        var file = Path.Combine(Path.GetTempPath(), $"portaqor-staff-{Guid.NewGuid():N}.pem");
        await File.WriteAllTextAsync(file, $"{certificate.ExportCertificatePem()}\n{key.ExportPkcs8PrivateKeyPem()}", Token);
        try
        {
            await using var site = await StaffSite.StartAsync(postgres, new Dictionary<string, string?> { ["Portaqor:Admin:ClientSecret"] = null, ["Portaqor:Admin:Certificate:File"] = file });
            site.Provider.ClientCertificate = certificate;
            await site.SignInAsync(StaffSite.Ana);
            Assert.False(site.Provider.LastExchange!.ContainsKey("client_secret"));
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>Only the staff page needs this certificate, so the portals' pages must not wait for its replacement.</summary>
    [Fact]
    public async Task An_ended_certificate_stops_the_sign_in_and_not_the_service()
    {
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=staff page", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-90), DateTimeOffset.UtcNow.AddDays(-1));
        var file = Path.Combine(Path.GetTempPath(), $"portaqor-staff-{Guid.NewGuid():N}.pem");
        await File.WriteAllTextAsync(file, $"{certificate.ExportCertificatePem()}\n{key.ExportPkcs8PrivateKeyPem()}", Token);
        try
        {
            await using var site = await StaffSite.StartAsync(postgres, new Dictionary<string, string?> { ["Portaqor:Admin:ClientSecret"] = null, ["Portaqor:Admin:Certificate:File"] = file });
            site.Provider.Person = StaffSite.Ana;
            site.Provider.ClientCertificate = certificate;
            using var client = site.Product.Client();

            await Echo.EchoWorld.IsReadingAsync(site.Product);
            using (var ready = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), Token)) Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
            using (var health = await client.GetAsync(new Uri("/health/dependencies", UriKind.Relative), Token))
                Assert.Contains("\"staff-sign-in\":\"unavailable\"", await health.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
            var browser = site.Browser();
            var (status, _, text) = await browser.OpenAsync("/admin");

            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Contains("Sign-in failed", text, StringComparison.Ordinal);
            Assert.Null(browser.Session);
            Assert.Null(site.Provider.LastExchange);
            Assert.Contains(site.Product.Logs.Entries, entry => entry.Contains("A staff sign-in failed", StringComparison.Ordinal) && entry.Contains("ended on", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static void AssertNothingSecretIsLogged(StaffSite site)
    {
        var logs = site.Product.Logs.ToString();
        foreach (var secret in new[] { site.Provider.LastRequest!["nonce"].ToString(), FakeIdentityProvider.ClientSecret, "eyJ" }) Assert.DoesNotContain(secret, logs, StringComparison.Ordinal);
    }
}
