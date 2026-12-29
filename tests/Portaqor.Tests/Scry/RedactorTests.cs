using System.Text;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Portaqor.Configuration;
using Portaqor.Scry;
using Portaqor.TestKit;

namespace Portaqor.Tests.Scry;

public sealed class RedactorTests
{
    private const string Token = "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJ4In0.c2lnbmF0dXJl-_x";

    private static readonly Redactor Plain = Create();

    [Theory]
    [InlineData("sig=x", "sig=[removed]")]
    [InlineData("whsec_x", "[removed]")]
    [InlineData("eyJx.y.", "[removed]")]
    [InlineData("bAsIc\u2002abcdefgh", "[removed]")]
    [InlineData("BEARER\tabcdefgh", "[removed]")]
    [InlineData($"before {Token} after", "before [removed] after")]
    [InlineData($"Authorization: Bearer {Token}", "Authorization: [removed]")]
    [InlineData("authorization: bearer opaque.token-1234", "authorization: [removed]")]
    [InlineData("Basic dXNlcjpwYXNzd29yZA==", "[removed]")]
    [InlineData("secret whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw", "secret [removed]")]
    [InlineData("Host=db;Password=abc;Database=x", "Host=db;Password=[removed];Database=x")]
    [InlineData("Password=\"a;b c\";Database=x", "Password=[removed];Database=x")]
    [InlineData("{\"clientSecret\": \"abc\", \"name\": \"x\"}", "{\"clientSecret\": [removed], \"name\": \"x\"}")]
    [InlineData("AccountName=x;AccountKey=abc+/==;EndpointSuffix=y", "AccountName=x;AccountKey=[removed];EndpointSuffix=y")]
    [InlineData("https://x.example.com/f?sv=1&sig=a%2Fb", "https://x.example.com/f?sv=1&sig=[removed]")]
    [InlineData("api-key: 12345", "api-key: [removed]")]
    [InlineData("Idempotency-Key: visitor-credential", "Idempotency-Key: [removed]")]
    [InlineData("portaqor-job-key: visitor-credential", "portaqor-job-key: [removed]")]
    [InlineData("X-Portaqor-Key: caller-credential", "X-Portaqor-Key: [removed]")]
    [InlineData("Cookie: __Host-portaqor-staff=session-credential; lang=en", "Cookie: __Host-portaqor-staff=[removed]; lang=en")]
    [InlineData("access_token=abc", "access_token=[removed]")]
    [InlineData("a -----BEGIN PRIVATE KEY-----\nMIIE\n-----END PRIVATE KEY----- b", "a [removed] b")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nMIIE that was cut", "[removed]")]
    [InlineData("Cannot open postgres://svc:InventedPw@db.example.test/x now", "Cannot open postgres://[removed]@db.example.test/x now")]
    [InlineData("https://token-only@api.example.test", "https://[removed]@api.example.test")]
    [InlineData("amqps://u:p@ss#w?rd@mq.example.test:5671/vhost", "amqps://[removed]@mq.example.test:5671/vhost")]
    [InlineData("{\"url\":\"redis:\\/\\/:InventedPw@cache.example.test\"}", "{\"url\":\"redis:\\/\\/[removed]@cache.example.test\"}")]
    public void What_looks_like_a_secret_is_removed(string text, string expected) => Assert.Equal(expected, Plain.Redact(text));

    [Theory]
    [InlineData("Copying from https://svc:InventedPw@files.example.test/a", "Copying from https://[removed]@files.example.test/a")]
    [InlineData("Tell ada@example.test about https://files.example.test/a", "Tell ada@example.test about https://files.example.test/a")]
    [InlineData("a\u202Eb", "a\uFFFDb")]
    public void What_staff_read_shows_no_password_of_an_address(string text, string shown) => Assert.Equal(shown, Redactor.Show(text));

    [Theory]
    [InlineData("""{"password":"abc\"hidden"}""")]
    [InlineData("""{"error":"{\"clientSecret\":\"hidden\"}"}""")]
    [InlineData("""{"error":"{\u0022api_key\u0022:\u0022hidden\u0022}"}""")]
    [InlineData("""Password="abc""hidden";Database=x""")]
    [InlineData("""password='abc''hidden'""")]
    [InlineData("password=\"hidden")]
    [InlineData("token=hidden")]
    public void Quotes_inside_a_secret_or_a_nested_message_do_not_expose_it(string text) =>
        Assert.DoesNotContain("hidden", Plain.Redact(text), StringComparison.Ordinal);

    [Theory]
    [InlineData("The rule contacts:read refused the row 5f0c1b9e-7d5a-4a53-9f5e-0c7c7f0a9b11.")]
    [InlineData("The password was not accepted.")]
    [InlineData("line one\nline two\tindented 100 % — ünïcode 👍🏽")]
    [InlineData("")]
    public void Ordinary_text_stays(string text) => Assert.Equal(text, Plain.Redact(text));

    [Fact]
    public void Configured_secrets_are_removed_in_every_form()
    {
        var redactor = Create(("ConnectionStrings:Portaqor", "Host=db;Username=u;Password=p+ss/w\"rd 1"), ("Portaqor:Database:DirectConnectionString", "Host=db;Password=short"));

        Assert.Equal("a [removed] b", redactor.Redact("a p+ss/w\"rd 1 b"));
        Assert.Equal("a [removed] b", redactor.Redact($"a {Uri.EscapeDataString("p+ss/w\"rd 1")} b"));
        Assert.Equal("a [removed] b", redactor.Redact("a p\\u002Bss/w\\u0022rd 1 b"));
        // Five letters are a common word.
        Assert.Equal("in short", redactor.Redact("in short"));
    }

    [Fact]
    public void A_replaced_secret_is_known_at_once()
    {
        var configuration = Configuration(("ConnectionStrings:Portaqor", "Host=db;Password=first-secret"));
        var redactor = new Redactor(SettingsLoader.Load(configuration, []));
        Assert.Equal("[removed] second-secret", redactor.Redact("first-secret second-secret"));

        configuration["ConnectionStrings:Portaqor"] = "Host=db;Password=second-secret";
        configuration.Reload();

        Assert.Equal("first-secret [removed]", redactor.Redact("first-secret second-secret"));
    }

    [Fact]
    public void Characters_that_break_storage_or_lie_to_a_reader_are_replaced()
    {
        Assert.Equal("a\uFFFDb\uFFFDc\uFFFDd\uFFFDe\uFFFDf", Plain.Redact("a\0b\u001bc\ud800d\u202ee\u2066f"));
        // A pair is one character and stays.
        Assert.Equal("\ud83d\udc4d\uFFFD", Plain.Redact("\ud83d\udc4d\udc4d"));
        Assert.Equal(4, Encoding.UTF8.GetByteCount(Plain.Redact("\ud83d\udc4d")));
    }

    [Fact]
    public void A_secret_at_the_cut_does_not_leave_its_beginning()
    {
        var redactor = Create(("ConnectionStrings:Portaqor", "Host=db;Password=0123456789abcdef"));

        for (var i = 0; i < 40; i++)
        {
            var text = redactor.Redact(new string('x', Redactor.LongestText - 20 + i) + " 0123456789abcdef " + new string('y', 10_000));
            Assert.InRange(text.Length, 1, Redactor.LongestText);
            Assert.DoesNotContain("0123", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Long_hostile_texts_take_no_time()
    {
        var text = string.Concat(Enumerable.Repeat("password=eyJa.eyJ-----BEGIN Bearer ", 100_000));

        await Task.Run(() => Plain.Redact(text)).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void An_exception_is_described_with_its_causes_but_without_stored_values()
    {
        var postgres = new PostgresException(
            "duplicate key value (email)=(anna@example.com)", "ERROR", "ERROR", "23505", detail: "Key (email)=(anna@example.com) exists.", tableName: "job", constraintName: "job_pk");
        var exception = Catch(() => throw new InvalidOperationException($"Password=abc failed", new AggregateException(postgres, new TimeoutException("late"))));

        var text = Plain.Describe(exception);

        Assert.StartsWith("System.InvalidOperationException: Password=[removed] failed\n", text, StringComparison.Ordinal);
        Assert.Contains(nameof(An_exception_is_described_with_its_causes_but_without_stored_values), text, StringComparison.Ordinal);
        Assert.Contains("Caused by Npgsql.PostgresException: 23505 job job_pk", text, StringComparison.Ordinal);
        Assert.Contains("Caused by System.TimeoutException: late", text, StringComparison.Ordinal);
        Assert.DoesNotContain("anna", text, StringComparison.Ordinal);
        Assert.Equal("done", Plain.Describe(new RedactedException("x", "done")));
    }

    private static Exception Catch(Action action) => Record.Exception(action)!;

    private static Redactor Create(params (string, string)[] settings) => new(SettingsLoader.Load(Configuration(settings), []));

    private static IConfigurationRoot Configuration(params (string Key, string Value)[] settings)
    {
        var values = TestModel.Short();
        foreach (var (key, value) in settings) values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
