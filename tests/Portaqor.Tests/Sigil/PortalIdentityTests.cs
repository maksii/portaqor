using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Hosting;
using Portaqor.Pipeline;
using Portaqor.Sigil;
using Portaqor.TestKit;

namespace Portaqor.Tests.Sigil;

public sealed class PortalIdentityTests : IAsyncDisposable
{
    private readonly FakePortal _portal = new();
    private readonly Guid _contact = Guid.NewGuid();

    public ValueTask DisposeAsync() => _portal.DisposeAsync();

    [Fact]
    public async Task The_application_can_verify_identity_with_only_the_pinned_keys_loaded()
    {
        var key = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(key, _portal.Key.PublicPem, TestContext.Current.CancellationToken);
            var settings = TestModel.Short();
            settings["Portaqor:Site:PublicKeys"] = key;
            settings["Portaqor:Site:Issuer"] = _portal.Issuer;
            settings["Portaqor:Site:ClientId"] = _portal.ClientId;
            var builder = WebApplication.CreateBuilder();
            builder.Configuration.AddInMemoryCollection(settings);
            builder.AddPortaqor(p => p.DataverseToken((_, _) => throw new InvalidOperationException("Unexpected call to Dataverse.")));
            await using var app = builder.Build();
            var verifier = app.Services.GetRequiredService<IPortalIdentityVerifier>();
            var signed = _portal.Create(new PortalContact(_contact));
            var request = Request(signed.Sign());
            request.Headers.Origin = settings["Portaqor:Site:Origin"];

            Assert.Null(await verifier.VerifyAsync("customers", request));
            var report = new StartupReport();
            await app.Services.GetRequiredService<PortalKeys>().LoadAsync(report, TestContext.Current.CancellationToken);
            Assert.Empty(report.Errors);

            var identity = Assert.IsType<PortalIdentity>(await verifier.VerifyAsync("customers", request));
            Assert.Equal(new SiteInfo("customers", "main", Guid.Parse(TestModel.WebsiteId)), identity.Site);
            Assert.Equal(_contact, identity.ContactId);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds((long)signed.Claims["exp"]!), identity.ExpiresAt);
            Assert.False(request.HttpContext.User.Identity?.IsAuthenticated);
        }
        finally
        {
            File.Delete(key);
        }
    }

    [Fact]
    public async Task Only_the_selected_site_can_verify_the_token()
    {
        await using var partners = new FakePortal(issuer: "partners.example.com");
        using var pinned = new PinnedKeys(_portal, partners);
        var tokens = await pinned.VerifierAsync();
        var verifier = new PortalIdentityVerifier(pinned.Sites, TestModel.Valid(_ => { }), tokens);
        var request = Request(_portal.Token(_contact));
        request.RouteValues["site"] = "partners";
        Assert.Equal(pinned.Customers.Info, (await verifier.VerifyAsync("customers", request))?.Site);
        Assert.Null(await verifier.VerifyAsync("unknown", request));
        Assert.Null(await verifier.VerifyAsync("Customers", request));
        request.Headers.Origin = "https://partners.example.com";
        Assert.Null(await verifier.VerifyAsync("partners", request));
        request.Headers.Authorization = $"Bearer {partners.Token(_contact)}";
        Assert.Equal(pinned.Partners.Info, (await verifier.VerifyAsync("partners", request))?.Site);
    }

    [Fact]
    public async Task A_bad_token_never_becomes_an_identity()
    {
        using var pinned = new PinnedKeys(_portal);
        var tokens = await pinned.VerifierAsync();
        var verifier = new PortalIdentityVerifier(pinned.Sites, TestModel.Valid(_ => { }), tokens);

        foreach (var bad in _portal.HostileTokens(new PortalContact(_contact)))
            Assert.Null(await verifier.VerifyAsync("customers", Request(bad.Text)));
    }

    [Fact]
    public async Task The_verifier_requires_page_headers_and_one_bearer_token()
    {
        using var pinned = new PinnedKeys(_portal);
        var tokens = await pinned.VerifierAsync();
        var verifier = new PortalIdentityVerifier(pinned.Sites, TestModel.Valid(_ => { }), tokens);
        var token = _portal.Token(_contact);
        Action<HttpRequest>[] rejected =
        [
            request => request.QueryString = new QueryString("?key=value"),
            request => request.Method = "OPTIONS",
            request => request.Method = "POST", // No content type.
            request => request.Headers.Origin = "https://other.example.com",
            request => request.Headers.Append("Origin", "https://customers.example.com"),
            request => { request.Headers.Remove("Origin"); request.Headers["Sec-Fetch-Site"] = "cross-site"; },
            request => request.Headers.Remove("Portaqor-Client"),
            request => request.Headers["Portaqor-Client"] = "0.1.0",
            request => request.Headers.Append("Portaqor-Client", "1.0.0"),
            request => request.Headers["Portaqor-Info"] = """{"undeclared":"value"}""",
            request => request.Headers["Portaqor-Job-Key"] = "key",
            request => request.Headers.Remove("Authorization"),
            request => request.Headers.Authorization = $"Basic {token}",
            request => request.Headers.Append("Authorization", $"Bearer {token}"),
        ];
        foreach (var change in rejected)
        {
            var request = Request(token);
            change(request);
            Assert.Null(await verifier.VerifyAsync("customers", request));
        }

        var sameOrigin = Request(token);
        sameOrigin.Headers.Remove("Origin");
        sameOrigin.Headers["Sec-Fetch-Site"] = "same-origin";
        sameOrigin.Method = "POST";
        sameOrigin.ContentType = "application/json";
        sameOrigin.Body = new MemoryStream("{}"u8.ToArray());
        Assert.Equal(_contact, (await verifier.VerifyAsync("customers", sameOrigin))?.ContactId);
        Assert.Equal(0, sameOrigin.Body.Position);
    }

    private static HttpRequest Request(string token)
    {
        var request = new DefaultHttpContext().Request;
        request.Method = "GET";
        request.Headers.Origin = "https://customers.example.com";
        request.Headers["Portaqor-Client"] = "1.0.0";
        request.Headers.Authorization = $"Bearer {token}";
        return request;
    }
}
