using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Storage;

/// <summary>The command <c>contact</c> beside a running service, with the real engine for jobs and the real sweep for files.</summary>
public sealed class ContactCommandTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.Parse("0c000000-0000-4000-8000-0000000000a1");
    private static readonly Guid Ben = Guid.Parse("0c000000-0000-4000-8000-0000000000b2");
    private static readonly string[] Kinds = ["jobs", "requests", "temporaryFiles", "audit", "requestProblems", "notifications", "notificationReceipts"];

    [Fact]
    public async Task One_contact_is_exported_and_erased_while_the_service_runs()
    {
        await using var product = await Product.StartAsync(postgres, Register, new()
        {
            Prepare = site =>
            {
                site.Dataverse.Add("contact", Ada, new { fullname = "Ada" });
                site.Dataverse.Add("contact", Ben, new { fullname = "Ben" });
            },
        });
        using var test = new TestDatabase(product.Database);
        foreach (var contact in new[] { Ada, Ben })
        {
            await SendAsync(product, contact, "operations/broken", 500);
            await SendAsync(product, contact, "operations/save", 200);
            using var client = product.Client(contact);
            using var claim = await client.PostAsJsonAsync("/v1/customers/notifications", new { subscriptions = new[] { new { type = "saved" } } }, TestContext.Current.CancellationToken);
            claim.EnsureSuccessStatusCode();
            await SendAsync(product, contact, "jobs/endless", 202);
            await test.ExecuteAsync("""
                INSERT INTO portaqor.temporary_file (id, environment, site, contact_id, owner_key, name, content_type, reserved_bytes, delete_after)
                VALUES (gen_random_uuid(), 'main', 'customers', $1, $1::text, 'marked.txt', 'text/plain', 1, now() + interval '1 hour')
                """, Uuid(contact));
        }

        await Eventually.TrueAsync(async () => await CountAsync(test, "job WHERE state = 'running'") == 2 && await CountAsync(test, "request_problem") == 2);

        var (code, output) = await product.RunAsync("contact", "export", Ada.ToString());
        Assert.Equal(0, code);
        using (var export = JsonDocument.Parse(output))
        {
            foreach (var kind in Kinds) Assert.NotEqual(0, export.RootElement.GetProperty(kind).GetArrayLength());
            Assert.DoesNotContain(Ben.ToString(), output, StringComparison.Ordinal);
        }

        (code, output) = await product.RunAsync("contact", "erase", Ada.ToString());
        Assert.True(code == 0, output);

        var left = new List<string>();
        foreach (var (table, _) in await Schema.TablesAsync(test))
        {
            if (await CountAsync(test, $"{table} t WHERE t::text LIKE '%{Ada}%'") > 0) left.Add(table);
        }

        Assert.Empty(left);
        Assert.Equal(1L, await CountAsync(test, "notification"));
        Assert.Equal(1L, await CountAsync(test, "notification_receipt"));
        Assert.Equal((1L, 1L, 1L), (await CountAsync(test, "job WHERE state = 'running'"), await CountAsync(test, "temporary_file"), await CountAsync(test, "request_problem")));
        Assert.Equal(1L, await CountAsync(test, "audit_entry WHERE operation = 'contact.erase' AND outcome = 'succeeded'"));
        // Its audit entries are still there, without the person.
        Assert.True(await CountAsync(test, "audit_entry WHERE erased_at IS NOT NULL") > 0);
    }

    [Theory]
    [InlineData("contact")]
    [InlineData("contact", "erase")]
    [InlineData("contact", "erase", "ada@example.com")]
    [InlineData("contact", "forget", "0c000000-0000-4000-8000-0000000000a1")]
    [InlineData("contact", "erase", "0c000000-0000-4000-8000-0000000000a1", "--dataverse-environment", "mian")]
    public async Task A_wrong_command_changes_nothing(params string[] arguments)
    {
        await using var product = await Product.BuildAsync(postgres, Register);
        using var test = new TestDatabase(product.Database);

        Assert.Equal(Hosting.CommandLine.UsageError, (await product.RunAsync(arguments)).Code);
        Assert.Equal(0L, await CountAsync(test, "audit_entry"));
    }

    private static void Register(PortaqorBuilder p)
    {
        p.Operation<Words, None>("broken").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle((_, _, _) => throw new InvalidOperationException());
        p.Message<Words>("saved", LiveDelivery.OneActiveTab);
        p.Operation<Words, None>("save").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, input, token) =>
        {
            await context.Live.SendToContactAsync(context.Originator.ContactId!.Value, input, token);
            return None.Value;
        });
        p.Job<Words, None>("endless").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Handle(async (_, _, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return None.Value;
        });
    }

    private static async Task SendAsync(Product product, Guid contact, string path, int expected)
    {
        using var client = product.Client(contact);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/customers/" + path) { Content = JsonContent.Create(new Words("x")) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var answer = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(expected, (int)answer.StatusCode);
    }

    private static async Task<long> CountAsync(TestDatabase test, string from) => (long)(await test.ScalarAsync("SELECT count(*) FROM portaqor." + from))!;

    private static NpgsqlParameter<Guid> Uuid(Guid value) => new() { TypedValue = value };

    private sealed record Words(string Text);
}
