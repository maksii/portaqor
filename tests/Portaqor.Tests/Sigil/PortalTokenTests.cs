using System.Text.Json.Nodes;
using Portaqor.Sigil;
using Portaqor.TestKit;

namespace Portaqor.Tests.Sigil;

public sealed class PortalTokenTests : IAsyncDisposable
{
    private static readonly PortalContact Ada = new(Guid.Parse("0c000000-0000-4000-8000-000000000001"));

    private readonly FakePortal _portal = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _portal.DisposeAsync();

    [Fact]
    public async Task A_correct_token_names_the_contact_and_its_end()
    {
        using var pinned = new PinnedKeys(_portal);
        var verifier = await pinned.VerifierAsync();
        var token = _portal.Create(Ada, "nonce");

        var accepted = Assert.IsType<TokenResult.Accepted>(await verifier.VerifyAsync(pinned.Customers, token.Sign(), Token));

        Assert.Equal(Ada.Id, accepted.ContactId);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds((long)token.Claims["exp"]!), accepted.ExpiresAt);
    }

    [Fact]
    public async Task Audience_and_application_must_both_match_the_exact_client_id()
    {
        using var pinned = new PinnedKeys(_portal);
        var verifier = await pinned.VerifierAsync();
        var token = _portal.Create(Ada).With(t => t.Claims["aud"] = _portal.ClientId + "/");
        Assert.Equal(new TokenResult.Refused(TokenFailure.Client), await verifier.VerifyAsync(pinned.Customers, token.Sign(), Token));
    }

    [Fact]
    public async Task An_ambiguous_header_is_refused_even_when_the_payload_is_valid()
    {
        using var pinned = new PinnedKeys(_portal);
        var verifier = await pinned.VerifierAsync();
        var token = _portal.Create(Ada);
        var text = token.SignText("""{"typ":"JWT","alg":"RS256","typ":"JWT"}""", token.Claims.ToJsonString());
        Assert.IsType<TokenResult.Refused>(await verifier.VerifyAsync(pinned.Customers, text, Token));
    }

    [Fact]
    public async Task Clock_tolerance_cannot_make_an_inverted_lifetime_valid()
    {
        using var pinned = new PinnedKeys(_portal);
        var verifier = await pinned.VerifierAsync();
        var now = pinned.Time.GetUtcNow().ToUnixTimeSeconds();
        var token = _portal.Create(Ada).With(t => (t.Claims["nbf"], t.Claims["exp"]) = (now + 5, now - 5));
        Assert.IsType<TokenResult.Refused>(await verifier.VerifyAsync(pinned.Customers, token.Sign(), Token));
    }

    [Fact]
    public async Task Every_hostile_token_is_refused_for_its_own_reason()
    {
        using var pinned = new PinnedKeys(_portal);
        var verifier = await pinned.VerifierAsync();

        var reasons = new Dictionary<string, TokenFailure>();
        foreach (var hostile in _portal.HostileTokens(Ada))
        {
            var result = await verifier.VerifyAsync(pinned.Customers, hostile.Text, Token);
            reasons.Add(hostile.Name, Assert.IsType<TokenResult.Refused>(result).Reason);
        }

        // Written by hand from what is wrong with each token.
        var expected = new Dictionary<string, TokenFailure>
        {
            ["signed with a foreign key"] = TokenFailure.Signature,
            ["changed claims under the old signature"] = TokenFailure.Signature,
            ["signature of zeros"] = TokenFailure.Signature,
            ["empty signature"] = TokenFailure.Signature,
            ["no signature part"] = TokenFailure.Malformed,
            ["alg none"] = TokenFailure.Algorithm,
            ["alg none with the old signature"] = TokenFailure.Algorithm,
            ["public key used as HS256 secret"] = TokenFailure.Algorithm,
            ["RS512"] = TokenFailure.Algorithm,
            ["PS256"] = TokenFailure.Algorithm,
            ["alg missing"] = TokenFailure.Algorithm,
            ["alg in lower case"] = TokenFailure.Algorithm,
            ["key in the header (jwk)"] = TokenFailure.Signature,
            ["key address in the header (jku)"] = TokenFailure.Signature,
            ["certificate address in the header (x5u)"] = TokenFailure.Signature,
            ["certificate in the header (x5c)"] = TokenFailure.Signature,
            ["kid that names a file"] = TokenFailure.Signature,
            ["other typ"] = TokenFailure.Header,
            ["typ missing"] = TokenFailure.Header,
            ["unknown critical extension"] = TokenFailure.Header,
            ["other issuer"] = TokenFailure.Issuer,
            ["issuer with https"] = TokenFailure.Issuer,
            ["issuer with a slash"] = TokenFailure.Issuer,
            ["issuer missing"] = TokenFailure.Issuer,
            ["other client ID"] = TokenFailure.Client,
            ["client ID in capitals"] = TokenFailure.Client,
            ["empty client ID"] = TokenFailure.Client,
            ["audience missing"] = TokenFailure.Client,
            ["several audiences"] = TokenFailure.Client,
            ["appid of another client"] = TokenFailure.Client,
            ["appid missing"] = TokenFailure.Client,
            ["expired"] = TokenFailure.Expired,
            ["not valid yet"] = TokenFailure.NotYetValid,
            ["exp missing"] = TokenFailure.Expired,
            ["exp as text"] = TokenFailure.Malformed,
            ["sub missing"] = TokenFailure.Subject,
            ["sub empty"] = TokenFailure.Subject,
            ["sub of zeros"] = TokenFailure.Subject,
            ["sub in braces"] = TokenFailure.Subject,
            ["sub without hyphens"] = TokenFailure.Subject,
            ["sub that is no ID"] = TokenFailure.Subject,
            ["sub as a list"] = TokenFailure.Malformed,
            ["sub twice"] = TokenFailure.Malformed,
            ["padding"] = TokenFailure.Malformed,
            ["standard Base64 characters"] = TokenFailure.Malformed,
            ["four parts"] = TokenFailure.Malformed,
            ["line break inside"] = TokenFailure.Malformed,
            ["larger than 8 KB"] = TokenFailure.Malformed,
            ["claims that are no JSON"] = TokenFailure.Malformed,
            ["claims that are a list"] = TokenFailure.Malformed,
            ["empty text"] = TokenFailure.Malformed,
            ["a word"] = TokenFailure.Malformed,
        };
        Assert.Empty(reasons.Except(expected));
        Assert.Empty(expected.Except(reasons));
    }

    [Fact]
    public async Task A_token_that_names_keys_or_addresses_makes_no_request()
    {
        await using var watched = await new FakePortal().StartAsync();
        _portal.HostileKeys = watched.Url;
        using var pinned = new PinnedKeys(_portal);
        pinned.Set("Portaqor:Sites:customers:Origin", watched.Url.ToString().TrimEnd('/'));
        var verifier = await pinned.VerifierAsync();

        foreach (var hostile in _portal.HostileTokens(Ada)) await verifier.VerifyAsync(pinned.Customers, hostile.Text, Token);
        // A flood of key IDs that nobody knows, correctly signed or not.
        for (var i = 0; i < 200; i++)
        {
            var token = _portal.Create(Ada).With(t => t.Header["kid"] = Guid.NewGuid().ToString("N"));
            if (i % 2 == 0) Assert.IsType<TokenResult.Accepted>(await verifier.VerifyAsync(pinned.Customers, token.Sign(), Token));
            else Assert.IsType<TokenResult.Refused>(await verifier.VerifyAsync(pinned.Customers, token.Sign(watched.Key.Rsa), Token));
        }

        Assert.Empty(watched.Requests);
    }

    [Theory]
    [InlineData(900 + 59, true)]
    [InlineData(900 + 61, false)]
    [InlineData(-59, true)]
    [InlineData(-61, false)]
    public async Task The_clocks_may_differ_by_60_seconds(int seconds, bool accepted)
    {
        using var pinned = new PinnedKeys(_portal);
        var verifier = await pinned.VerifierAsync();
        // Whole seconds, as in the token.
        var issued = DateTimeOffset.FromUnixTimeSeconds(pinned.Time.GetUtcNow().ToUnixTimeSeconds() + 3600);
        pinned.Time.SetUtcNow(issued);
        var token = _portal.Token(Ada.Id);
        // A test clock only goes forward, so the token of the future is made on another one.
        if (seconds < 0) token = _portal.Create(Ada).With(t => (t.Claims["iat"], t.Claims["nbf"], t.Claims["exp"]) = (Moved(-seconds), Moved(-seconds), Moved(900 - seconds))).Sign();
        else pinned.Time.Advance(TimeSpan.FromSeconds(seconds));

        Assert.Equal(accepted, await verifier.VerifyAsync(pinned.Customers, token, Token) is TokenResult.Accepted);

        JsonNode Moved(int by) => issued.ToUnixTimeSeconds() + by;
    }

    [Fact]
    public async Task A_token_of_another_portal_is_refused_also_when_both_have_the_same_key()
    {
        await using var partners = new FakePortal(issuer: "partners.example.test");
        using var pinned = new PinnedKeys(_portal, partners);
        // Both sites accept both keys: only the issuer tells them apart.
        pinned.Pin("customers", 1, partners.Key.PublicPem, "2100-01-01").Pin("partners", 1, _portal.Key.PublicPem, "2100-01-01");
        var verifier = await pinned.VerifierAsync();
        var token = partners.Token(Ada.Id);

        Assert.IsType<TokenResult.Accepted>(await verifier.VerifyAsync(pinned.Partners, token, Token));
        Assert.Equal(new TokenResult.Refused(TokenFailure.Issuer), await verifier.VerifyAsync(pinned.Customers, token, Token));
        Assert.Equal(new TokenResult.Refused(TokenFailure.Signature), await verifier.VerifyAsync(pinned.Sites.Find("shop")!, token, Token));
    }

    [Fact]
    public async Task A_replaced_certificate_refuses_nobody_and_a_removed_key_everybody()
    {
        var old = _portal.Key;
        var before = _portal.Create(Ada);
        using var next = new PortalKey();
        using var pinned = new PinnedKeys(_portal);
        pinned.Pin("customers", 0, old.CertificatePem()).Pin("customers", 1, next.CertificatePem());
        var both = await pinned.VerifierAsync();

        Assert.IsType<TokenResult.Accepted>(await both.VerifyAsync(pinned.Customers, before.Sign(), Token));
        Assert.IsType<TokenResult.Accepted>(await both.VerifyAsync(pinned.Customers, before.Sign(next.Rsa), Token));

        pinned.Pin("customers", 0, next.PublicPem, "2100-01-01").Pin("customers", 1, next.PublicPem, "2100-01-01");
        var onlyNew = await pinned.VerifierAsync();
        Assert.Equal(new TokenResult.Refused(TokenFailure.Signature), await onlyNew.VerifyAsync(pinned.Customers, before.Sign(), Token));
        Assert.IsType<TokenResult.Accepted>(await onlyNew.VerifyAsync(pinned.Customers, before.Sign(next.Rsa), Token));
    }

    [Fact]
    public async Task A_key_is_not_accepted_after_its_end()
    {
        using var pinned = new PinnedKeys(_portal);
        pinned.Pin("customers", 0, _portal.Key.PublicPem, pinned.Time.GetUtcNow().AddDays(2).ToString("yyyy-MM-dd", null));
        var verifier = await pinned.VerifierAsync();

        // The last day counts completely.
        pinned.Time.SetUtcNow(new DateTimeOffset(pinned.Time.GetUtcNow().AddDays(2).Date, TimeSpan.Zero).AddHours(23.9));
        Assert.IsType<TokenResult.Accepted>(await verifier.VerifyAsync(pinned.Customers, _portal.Token(Ada.Id), Token));

        pinned.Time.Advance(TimeSpan.FromHours(0.2));
        Assert.Equal(new TokenResult.Refused(TokenFailure.KeyEnded), await verifier.VerifyAsync(pinned.Customers, _portal.Token(Ada.Id), Token));
    }

    [Fact]
    public async Task Without_loaded_keys_nobody_is_accepted()
    {
        using var pinned = new PinnedKeys(_portal);
        pinned.Pin("partners", 0, "no key");
        Assert.Single(await pinned.LoadAsync());

        var verifier = new PortalTokenVerifier(pinned.Keys, pinned.Time);

        Assert.IsType<TokenResult.Refused>(await verifier.VerifyAsync(pinned.Customers, _portal.Token(Ada.Id), Token));
    }
}
