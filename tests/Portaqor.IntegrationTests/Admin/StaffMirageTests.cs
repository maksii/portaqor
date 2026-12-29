using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Admin;
using Portaqor.Configuration;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Hosting;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Admin;

[CollectionDefinition(Name)]
public sealed class MirageGroup
{
    public const string Name = "Mirage";
}

/// <summary>Sign-in and roles against the simulated Entra ID and Dataverse, which answer in their own way and not in that of these tests.</summary>
[Collection(MirageGroup.Name)]
public sealed class StaffMirageTests(PostgresFixture postgres, MirageFixture mirage)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_session_ends_after_eight_hours_of_steady_use_and_its_cookie_belongs_to_this_host()
    {
        await using var site = await MirageStaffSite.StartAsync(postgres, await mirage.EnvironmentAsync());
        var browser = await site.SignInAsync("admin");

        var cookie = browser.SetCookies.Last(header => header.StartsWith("__Host-portaqor-staff=", StringComparison.Ordinal));
        Assert.Equal(["httponly", "path=/", "samesite=lax", "secure"], cookie.Split("; ").Skip(1).Select(part => part.ToLowerInvariant()).Order(StringComparer.Ordinal));
        for (var hour = 1; hour < 8; hour++)
        {
            await PassAsync("1 hour");
            Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/admin/jobs")).StatusCode);
        }

        await PassAsync("1 hour");
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/admin/jobs")).StatusCode);

        // The clock of the database counts, so its times move back in place of the clock moving on.
        Task PassAsync(string time) => site.Source.ExecuteAsync(
            $"UPDATE portaqor.staff_session SET created_at = created_at - interval '{time}', expires_at = expires_at - interval '{time}', role_checked_at = role_checked_at - interval '{time}'");
    }

    [Fact]
    public async Task Neither_side_opens_the_other()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var site = await MirageStaffSite.StartAsync(postgres, environment);
        await StoredWorld.AddAsync(site.Source);

        // A contact with a valid token and the cookies of the portal.
        var visitor = site.Browser();
        foreach (var address in new[] { "/admin", "/admin/jobs", $"/admin/jobs/{StoredWorld.Failed}" })
        {
            using var page = new HttpRequestMessage(HttpMethod.Get, new Uri(site.PublicUrl, address));
            page.Headers.Authorization = new("Bearer", await environment.TokenAsync("ada", "customers"));
            page.Headers.Add("Cookie", await environment.SignInAsync("ada", "customers"));
            using var response = await visitor.SendAsync(page);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.StartsWith("/admin/sign-in", response.Headers.Location!.AbsolutePath, StringComparison.Ordinal);
        }

        var (status, message) = await visitor.PostAsync(
            $"/admin/api/jobs/{StoredWorld.Queued}/cancel", change: request => request.Headers.Authorization = new("Bearer", environment.TokenAsync("ada", "customers").Result));
        Assert.Equal((HttpStatusCode.Unauthorized, "Your session has ended. Sign in again."), (status, message));

        // Somebody of the organization without one of the two roles.
        await site.RefusedAsync("neither");

        // An administrator of the staff page is nobody for the page API. The same call of the contact is answered.
        var staff = await site.SignInAsync("admin");
        var token = await environment.TokenAsync("ada", "customers");
        const string Address = "/v1/customers/operations/case.update";
        Assert.Equal(HttpStatusCode.Unauthorized, (await site.CallAsync(staff, Address, null)).Status);
        Assert.Equal(HttpStatusCode.OK, (await site.CallAsync(visitor, Address, token)).Status);
    }

    [Fact]
    public async Task Staff_find_a_denied_request_from_the_reference_that_the_visitor_saw()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var site = await MirageStaffSite.StartAsync(postgres, environment);
        var (status, answer) = await site.CallAsync(site.Browser(), "/v1/customers/operations/case.archive", await environment.TokenAsync("ada", "customers"));
        Assert.Equal(HttpStatusCode.Forbidden, status);
        var reference = answer.GetProperty("reference").GetString()!;

        var browser = await site.SignInAsync("viewer");
        var text = "";
        // The outcome is stored after the log lines, so the page can show the call a moment earlier.
        await Eventually.TrueAsync(async () => (text = (await browser.OpenAsync($"/admin/reference?number={reference}")).Text).Contains(">Denied<", StringComparison.Ordinal));

        Assert.Contains("operation case.archive", text, StringComparison.Ordinal);
        Assert.Contains(environment.Main.Contacts["ada"].ToString("D"), text, StringComparison.Ordinal);
        Assert.Contains("<h2 id=\"log\">Log</h2>", text, StringComparison.Ordinal);
        Assert.Matches($"href=\"https://telemetry\\.example\\.test/trace/[0-9a-f]{{32}}\\?ref={reference}\"", text);
        Assert.DoesNotContain("PAYLOAD", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_viewer_changes_nothing_and_every_attempt_is_audited()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var site = await MirageStaffSite.StartAsync(postgres, environment);
        await StoredWorld.AddAsync(site.Source, site.Services);
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET contact_id = $1 WHERE id = $2", environment.Main.Contacts["ada"], StoredWorld.Succeeded);

        await StaffChanges.RefusedToViewerAsync(site.Services, site.Source, await site.SignInAsync("viewer"), environment.Main.Staff["viewer"]);

        var admin = await site.SignInAsync("admin");
        await StaffChanges.SucceedAsync(site.Services, site.Source, admin, environment.Main.Staff["admin"]);
        await StaffChanges.ConflictAsync(site.Source, admin, environment.Main.Staff["admin"]);
    }

    [Fact]
    public async Task A_role_that_was_taken_away_ends_access_at_the_next_change()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var site = await MirageStaffSite.StartAsync(postgres, environment);
        await StoredWorld.AddAsync(site.Source);
        await using var people = new People(environment.Client());
        await people.GiveAsync("neither", environment.Main.Staff["neither"], AdminSettings.AdminRole);
        var browser = await site.SignInAsync("neither");

        await people.TakeAsync("neither", AdminSettings.AdminRole);

        Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Queued}/cancel")).Status);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/admin/jobs")).StatusCode);
        Assert.Equal("queued", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Queued));
        await site.RefusedAsync("neither");
    }

    [Fact]
    public async Task Only_an_enabled_user_of_the_primary_environment_with_this_object_id_comes_in()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var site = await MirageStaffSite.StartAsync(postgres, environment);
        await using var people = new People(environment.Client());
        await using var others = new People(environment.Client("setup", "second"));
        var admin = environment.Main.Staff["admin"];

        // Entra ID lets a disabled person in for a while, but this environment does not. So the person is already here.
        var browser = await site.SignInAsync("admin");
        await people.ChangeAsync(admin, new { isdisabled = true }, new { isdisabled = false });
        await site.Source.AgeRoleAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/admin/jobs")).StatusCode);
        Assert.Equal(0, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.staff_session"));
        await people.UndoAsync();
        await site.SignInAsync("admin");

        // The same name and the same email prove nothing.
        await people.ChangeAsync(
            environment.Main.Staff["neither"], new { fullname = "Sana Admin", domainname = "admin@staff.example.test" }, new { fullname = "Nora Neither", domainname = "neither@staff.example.test" });
        await site.RefusedAsync("neither");

        // An administrator of the other environment only.
        await others.AddUserAsync(environment.Main.Staff["neither"], "Nora Neither");
        await others.GiveAsync("neither", environment.Main.Staff["neither"], AdminSettings.AdminRole);
        await site.RefusedAsync("neither");
    }

    [Fact]
    public async Task A_role_counts_through_a_team_and_by_its_root_role()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var site = await MirageStaffSite.StartAsync(postgres, environment);
        await using var people = new People(environment.Client());
        await site.SignInAsync("teamadmin");

        // In a child unit Dataverse has a copy of every role, with an ID of its own. A user of another unit gets such a role only through a team of the unit.
        var unit = await people.AddUnitAsync("South");
        var foreign = await people.AddRoleAsync("Portaqor Admin", unit, root: null);
        var team = await people.AddTeamAsync("South staff", unit, environment.Main.Staff["neither"]);
        await people.GiveTeamAsync(team, foreign);
        await site.RefusedAsync("neither");

        var copy = await people.AddRoleAsync("Portaqor Viewer", unit, AdminSettings.ViewerRole);
        await people.GiveTeamAsync(team, copy);
        var browser = await site.SignInAsync("neither");
        Assert.Equal("viewer", await site.Source.ScalarAsync<string>("SELECT role FROM portaqor.staff_session ORDER BY created_at DESC LIMIT 1"));
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Queued}/cancel")).Status);
    }

    /// <summary>Changes users and roles of one organization and takes everything back at the end, because other tests use the same people.</summary>
    private sealed class People(HttpClient setup) : IAsyncDisposable
    {
        private readonly Stack<Func<Task>> _undo = new();
        private readonly Dictionary<(string Person, Guid Role), Guid> _given = [];

        public async Task ChangeAsync(Guid objectId, object change, object back)
        {
            var user = await UserAsync(objectId);
            await SendAsync(HttpMethod.Patch, $"systemusers({user})", change);
            _undo.Push(() => SendAsync(HttpMethod.Patch, $"systemusers({user})", back));
        }

        public async Task AddUserAsync(Guid objectId, string name)
        {
            var root = (await ReadAsync("businessunits?$select=businessunitid&$filter=_parentbusinessunitid_value eq null"))[0].GetProperty("businessunitid").GetGuid();
            var user = await SendAsync(HttpMethod.Post, "systemusers", new Dictionary<string, object>
            {
                ["firstname"] = name.Split(' ')[0], ["lastname"] = name.Split(' ')[1], ["domainname"] = "neither@staff.example.test", ["azureactivedirectoryobjectid"] = objectId,
                ["businessunitid@odata.bind"] = $"/businessunits({root})",
            });
            _undo.Push(() => SendAsync(HttpMethod.Patch, $"systemusers({user})", new { isdisabled = true }));
        }

        public async Task<Guid> AddUnitAsync(string name)
        {
            var root = (await ReadAsync("businessunits?$select=businessunitid&$filter=_parentbusinessunitid_value eq null"))[0].GetProperty("businessunitid").GetGuid();
            return await SendAsync(HttpMethod.Post, "businessunits", new Dictionary<string, object> { ["name"] = name, ["parentbusinessunitid@odata.bind"] = $"/businessunits({root})" });
        }

        public Task<Guid> AddRoleAsync(string name, Guid unit, Guid? root)
        {
            var role = new Dictionary<string, object> { ["name"] = name, ["businessunitid@odata.bind"] = $"/businessunits({unit})" };
            if (root is { } id) role["parentrootroleid@odata.bind"] = $"/roles({id})";
            return SendAsync(HttpMethod.Post, "roles", role);
        }

        public async Task GiveAsync(string person, Guid objectId, Guid role)
        {
            var user = await UserAsync(objectId);
            await SendAsync(HttpMethod.Post, $"systemusers({user})/systemuserroles_association/$ref", new Dictionary<string, object> { ["@odata.id"] = new Uri(setup.BaseAddress!, $"roles({role})").AbsoluteUri });
            _given[(person, role)] = user;
            _undo.Push(() => TakeAsync(person, role));
        }

        public async Task<Guid> AddTeamAsync(string name, Guid unit, Guid member)
        {
            var team = await SendAsync(HttpMethod.Post, "teams", new Dictionary<string, object> { ["name"] = name, ["teamtype"] = 0, ["businessunitid@odata.bind"] = $"/businessunits({unit})" });
            var user = await UserAsync(member);
            await SendAsync(HttpMethod.Post, $"teams({team})/teammembership_association/$ref", new Dictionary<string, object> { ["@odata.id"] = new Uri(setup.BaseAddress!, $"systemusers({user})").AbsoluteUri });
            _undo.Push(() => SendAsync(HttpMethod.Delete, $"teams({team})/teammembership_association({user})/$ref"));
            return team;
        }

        public async Task GiveTeamAsync(Guid team, Guid role)
        {
            await SendAsync(HttpMethod.Post, $"teams({team})/teamroles_association/$ref", new Dictionary<string, object> { ["@odata.id"] = new Uri(setup.BaseAddress!, $"roles({role})").AbsoluteUri });
            _undo.Push(() => SendAsync(HttpMethod.Delete, $"teams({team})/teamroles_association({role})/$ref"));
        }

        public async Task TakeAsync(string person, Guid role)
        {
            if (_given.Remove((person, role), out var user)) await SendAsync(HttpMethod.Delete, $"systemusers({user})/systemuserroles_association({role})/$ref");
        }

        public async Task UndoAsync()
        {
            while (_undo.TryPop(out var undo)) await undo();
        }

        public async ValueTask DisposeAsync()
        {
            await UndoAsync();
            setup.Dispose();
        }

        private async Task<Guid> UserAsync(Guid objectId) => (await ReadAsync($"systemusers?$select=systemuserid&$filter=azureactivedirectoryobjectid eq {objectId}"))[0].GetProperty("systemuserid").GetGuid();

        private async Task<List<JsonElement>> ReadAsync(string address) =>
            [.. (await setup.GetFromJsonAsync<JsonElement>(new Uri(address, UriKind.Relative), Token)).GetProperty("value").EnumerateArray()];

        /// <returns>The ID of a new row.</returns>
        private async Task<Guid> SendAsync(HttpMethod method, string address, object? body = null)
        {
            using var request = new HttpRequestMessage(method, new Uri(address, UriKind.Relative)) { Content = body is null ? null : JsonContent.Create(body) };
            using var response = await setup.SendAsync(request, CancellationToken.None);
            Assert.True(response.IsSuccessStatusCode, $"{method} {address}: {response.StatusCode} {await response.Content.ReadAsStringAsync(CancellationToken.None)}");
            return response.Headers.TryGetValues("OData-EntityId", out var values) && values.Single().Split('(', ')') is [.., var id, _] && Guid.TryParse(id, out var row) ? row : default;
        }
    }
}

/// <summary>The product with the staff page on the simulated environment.</summary>
internal sealed class MirageStaffSite : IAsyncDisposable
{
    private readonly Product _product;
    private readonly MirageEnvironment _mirage;
    private readonly RemoteCertificateValidationCallback _trust;

    private MirageStaffSite(Product product, MirageEnvironment mirage, RemoteCertificateValidationCallback trust)
    {
        (_product, _mirage, _trust) = (product, mirage, trust);
        Source = NpgsqlDataSource.Create(product.Database);
    }

    public CollectedLogs Logs => _product.Logs;

    public NpgsqlDataSource Source { get; }

    public IServiceProvider Services => _product.Services;

    /// <summary>The address that is registered for the staff application, with TLS as behind a proxy.</summary>
    public Uri PublicUrl => new UriBuilder(_mirage.Backend) { Scheme = Uri.UriSchemeHttps }.Uri;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static async Task<MirageStaffSite> StartAsync(PostgresFixture postgres, MirageEnvironment mirage)
    {
        var main = mirage.Main;
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var trust = Trust(X509Certificate2.CreateFromPem(await http.GetStringAsync(main.CertificateAuthority, Token)));
        var product = await Product.StartAsync(postgres, StaffSite.Register, new ProductOptions
        {
            Mirage = new MirageSites(mirage, "customers", "field"),
            Settings = new Dictionary<string, string?>
            {
                ["Portaqor:Workers:Roles:0"] = "Api",
                ["Portaqor:Admin:PublicUrl"] = new UriBuilder(mirage.Backend) { Scheme = Uri.UriSchemeHttps }.Uri.AbsoluteUri,
                ["Portaqor:Admin:TenantId"] = main.TenantId.ToString("D"),
                ["Portaqor:Admin:ClientId"] = main.AdminClientId,
                ["Portaqor:Admin:ClientSecret"] = "invented-admin-secret",
                ["Portaqor:Admin:Authority"] = main.StaffAuthority.AbsoluteUri,
                // Mirage gives an ID token only together with a scope of the application itself.
                ["Portaqor:Admin:Scopes:0"] = "openid",
                ["Portaqor:Admin:Scopes:1"] = "profile",
                ["Portaqor:Admin:Scopes:2"] = $"{main.AdminClientId}/.default",
                ["Portaqor:Admin:TelemetryUrl"] = "https://telemetry.example.test/trace/{trace}?ref={reference}",
                ["Portaqor:WebhookEndpoints:erp:Url"] = "https://erp.example.test/hooks",
                ["Portaqor:WebhookEndpoints:erp:Types:0"] = "order.changed",
                ["Portaqor:WebhookEndpoints:erp:Secrets"] = "whsec_" + Convert.ToBase64String(new byte[32]),
                ["Portaqor:WebhookEndpoints:crm:Url"] = "https://crm.example.test/hooks",
                ["Portaqor:WebhookEndpoints:crm:Types:0"] = "order.changed",
                ["Portaqor:WebhookEndpoints:crm:Secrets"] = "whsec_" + Convert.ToBase64String(new byte[32]),
            },
            Services = services => services.Configure<OpenIdConnectOptions>(StaffSignIn.Scheme, options => options.BackchannelHttpHandler = new SocketsHttpHandler
            {
                UseProxy = false, SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = trust },
            }),
        });
        return new MirageStaffSite(product, mirage, trust);
    }

    public StaffBrowser Browser() => new(_product.Url, PublicUrl, _trust);

    /// <summary>A call as a page of the portal sends it, with whatever cookies the browser has.</summary>
    public async Task<(HttpStatusCode Status, JsonElement Answer)> CallAsync(StaffBrowser browser, string address, string? token)
    {
        using var call = new HttpRequestMessage(HttpMethod.Post, new Uri(PublicUrl, address)) { Content = JsonContent.Create(new { text = "PAYLOAD" }) };
        call.Headers.Add("Origin", _mirage.Main.Portals["customers"].Origin.GetLeftPart(UriPartial.Authority));
        call.Headers.Add("Portaqor-Client", "1.0.0");
        call.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
        if (token is not null) call.Headers.Authorization = new("Bearer", token);
        using var response = await browser.SendAsync(call);
        return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>(Token));
    }

    /// <summary>A browser whose person has gone through the whole sign-in.</summary>
    public async Task<StaffBrowser> SignInAsync(string person)
    {
        var (browser, status, text) = await TryAsync(person);
        Assert.True(status == HttpStatusCode.OK && browser.Session is not null, $"{status}\n{text}\n{Logs}");
        return browser;
    }

    /// <summary>The person proves who it is, and still does not come in.</summary>
    public async Task RefusedAsync(string person)
    {
        var (browser, status, text) = await TryAsync(person);
        Assert.True(status == HttpStatusCode.Forbidden && browser.Session is null, $"{status}\n{text}\n{Logs}");
        Assert.Contains("No access", text, StringComparison.Ordinal);
    }

    /// <summary>The person chooses an account on the page of Entra ID, which is a form there. Afterwards the browser is back on the staff page.</summary>
    private async Task<(StaffBrowser Browser, HttpStatusCode Status, string Text)> TryAsync(string person)
    {
        var browser = Browser();
        using var begin = await browser.GetAsync("/admin/sign-in");
        var authorize = begin.Headers.Location!;
        var form = QueryHelpers.ParseQuery(authorize.Query).ToDictionary(pair => pair.Key, pair => pair.Value.ToString());
        form["oid"] = _mirage.Main.Staff[person].ToString("D");
        using var choose = new HttpRequestMessage(HttpMethod.Post, authorize.GetLeftPart(UriPartial.Path)) { Content = new FormUrlEncodedContent(form) };
        choose.Headers.Add("Origin", authorize.GetLeftPart(UriPartial.Authority));
        using var back = await browser.SendAsync(choose);
        if (back.Headers.Location is not { } callback) return (browser, back.StatusCode, await back.Content.ReadAsStringAsync(Token));
        var (status, _, text) = await browser.OpenAsync(callback.AbsoluteUri);
        return (browser, status, text);
    }

    public async ValueTask DisposeAsync()
    {
        await Source.DisposeAsync();
        await _product.DisposeAsync();
    }

    /// <summary>Only the certificate authority of this environment, for the name that was asked for.</summary>
    private static RemoteCertificateValidationCallback Trust(X509Certificate2 authority) => (_, certificate, chain, errors) =>
    {
        if (certificate is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)) return false;
        chain!.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(authority);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(new X509Certificate2(certificate));
    };
}
