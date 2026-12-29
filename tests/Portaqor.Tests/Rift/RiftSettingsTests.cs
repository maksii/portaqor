using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Rift;
using Portaqor.TestKit;

namespace Portaqor.Tests.Rift;

public sealed class RiftSettingsTests
{
    private const string Hash = "sha256:0000000000000000000000000000000000000000000000000000000000000000";

    private static readonly (string, string?)[] Settings =
    [
        ("Portaqor:Callers:key:KeyHashes", Hash),
        ("Portaqor:Callers:token:Issuer", "https://login.microsoftonline.com/10000000-0000-0000-0000-000000000001/v2.0"),
        ("Portaqor:Callers:token:Audience", "api://portaqor"),
        ("Portaqor:Callers:token:ClientIds:0", "10000000-0000-0000-0000-000000000002"),
        ("Portaqor:Callers:signed:Secrets", "secret-of-the-provider"),
    ];

    [Theory]
    [InlineData("key")]
    [InlineData("token")]
    [InlineData("signed")]
    public void An_event_without_a_place_for_its_id_stops_the_start(string name)
    {
        Assert.Contains("say where the event ID is", Problem(name, _ => { }), StringComparison.Ordinal);
        Assert.Contains("exactly one of EventId and EventIdHeader", Problem(name, entry => entry.EventId(input => input.Id).EventIdHeader("X-Id")), StringComparison.Ordinal);

        static string Problem(string name, Action<EventBuilder<Change>> configure) => TestModel.OneProblem(p => Register(p, name, configure), changes: [.. Settings.Where(entry => entry.Item1.Contains(name, StringComparison.Ordinal))]);
    }

    [Theory]
    [InlineData("key")]
    [InlineData("token")]
    [InlineData("signed")]
    public void With_one_place_the_start_goes_on(string name)
    {
        foreach (var configure in (Action<EventBuilder<Change>>[])[entry => entry.EventId(input => input.Id), entry => entry.EventIdHeader("X-Id")])
        {
            var registrations = TestModel.Valid(p => Register(p, name, configure), changes: [.. Settings.Where(entry => entry.Item1.Contains(name, StringComparison.Ordinal))]);
            Assert.Equal($"hook:{name}:changed", registrations.Callers[name].Events["changed"].JobType);
        }
    }

    [Fact]
    public void A_caller_cannot_relax_timestamp_verification()
    {
        const string Window = "Portaqor:Callers:signed:SignatureWindow";
        var problem = TestModel.OneProblem(p => Register(p, "signed", entry => entry.EventId(input => input.Id)),
            changes: [Settings[^1], (Window, "00:05:01")]);
        Assert.Contains("00:05:00", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_site_cannot_have_the_address_of_incoming_events()
    {
        Assert.Contains("incoming events", TestModel.OneProblem(changes: ("Portaqor:Site:Name", "hooks")), StringComparison.Ordinal);
        // An environment is not part of an address.
        TestModel.Valid(_ => { }, changes: ("Portaqor:Dataverse:Name", "hooks"));
    }

    [Fact]
    public void The_keys_of_an_issuer_can_be_files()
    {
        var registrations = TestModel.Valid(
            p => Register(p, "token", entry => entry.EventId(input => input.Id)),
            changes: [.. Settings.Where(entry => entry.Item1.Contains("token", StringComparison.Ordinal)), ("Portaqor:Callers:token:PublicKeys:0:File", "issuer.pem"), ("Portaqor:Callers:token:PublicKeys:0:ExpiresOn", "2030-01-31")]);

        var key = Assert.Single(registrations.Callers["token"].Settings.PublicKeys);
        Assert.Equal(("issuer.pem", new DateOnly(2030, 1, 31)), (key.File, key.ExpiresOn));
    }

    private static CallerSignIn SignIn(string name) => name switch
    {
        "key" => CallerSignIn.ApiKey("X-Key"),
        "token" => CallerSignIn.OAuth(),
        _ => CallerSignIn.HmacSha256(_ => null),
    };

    private static void Register(PortaqorBuilder p, string name, Action<EventBuilder<Change>> configure)
    {
        var entry = p.Caller(name, SignIn(name)).Event<Change>("changed");
        configure(entry);
        entry.Handle((_, _, _) => Task.CompletedTask);
    }

    public sealed record Change(string? Id);
}

public sealed class WebhookSignatureTests
{
    // The example in the documentation of Standard Webhooks.
    private const string Secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";
    private const string Id = "msg_p5jXN8AQM9LWM0D4loKWxJek";
    private const long Timestamp = 1614265330;
    private const string Signature = "v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=";
    private static readonly byte[] Body = """{"test": 2432232314}"""u8.ToArray();

    [Fact]
    public void The_published_example_has_the_published_signature() => Assert.Equal(Signature, WebhookSignature.Sign([Secret], Id, Timestamp, Body));

    [Fact]
    public async Task A_header_without_a_usable_signature_is_refused_before_reading_the_body()
    {
        var registrations = TestModel.Valid(
            p => p.Caller("signed", CallerSignIn.StandardWebhooks()).Event<RiftSettingsTests.Change>("change").Handle((_, _, _) => Task.CompletedTask),
            changes: ("Portaqor:Callers:signed:Secrets", Secret));
        var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(Timestamp));
        using var tokens = new CallerTokens(registrations, new TestEnvironment(), time);
        var verifier = new CallerVerifier(tokens, time);
        var headers = new HeaderDictionary { ["webhook-id"] = Id, ["webhook-timestamp"] = "1614265330", ["webhook-signature"] = "v2,unknown v1,short" };

        await Assert.ThrowsAsync<CallerRefusedException>(async () => await verifier.CheckHeadersAsync(registrations.Callers["signed"], headers, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Two_secrets_give_two_signatures()
    {
        var other = "whsec_" + Convert.ToBase64String(new byte[32]);

        var header = WebhookSignature.Sign([other, Secret], Id, Timestamp, Body);

        Assert.Equal([WebhookSignature.Sign([other], Id, Timestamp, Body), Signature], header.Split(' '));
        Assert.Equal(2, WebhookSignature.Read(header).Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("v1,")]
    [InlineData("v1,AAAA")]
    [InlineData("v1a,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=")]
    [InlineData("v2,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=")]
    [InlineData("g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=")]
    [InlineData("v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OEAAAA=")]
    public void Anything_else_in_the_list_is_no_signature(string header) => Assert.Empty(WebhookSignature.Read(header));

    [Fact]
    public void Text_in_front_of_the_body_is_utf8() => Assert.Equal(Encoding.UTF8.GetBytes("ä.5."), WebhookSignature.Prefix("ä", "5"));
}
