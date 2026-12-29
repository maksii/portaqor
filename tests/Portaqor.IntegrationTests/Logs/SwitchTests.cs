using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Logs;

/// <summary>Detailed logging for one contact, operation or job.</summary>
public sealed class SwitchTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.Parse("0c000000-0000-4000-8000-0000000000a1");
    private static readonly Guid Ben = Guid.Parse("0c000000-0000-4000-8000-0000000000b2");
    private static readonly string[] Types = ["import", "export"];
    private static readonly string[] Operations = ["silent", "talkative"];

    [Fact]
    public async Task Details_of_one_contact_come_from_every_instance_within_seconds_and_from_nobody_else()
    {
        await using var first = await StartAsync();
        await using var second = await first.StartAnotherAsync();
        using var test = new TestDatabase(first.Database);

        Assert.All([await IsDetailedAsync(first, Ada), await IsDetailedAsync(second, Ada)], Assert.False);
        var (code, output) = await first.RunAsync("log", "detail", "contact", Ada.ToString());
        Assert.StartsWith("Detailed logging is on for 1 h. To end it early: log detail end ", output, StringComparison.Ordinal);
        Assert.Equal(0, code);

        await Eventually.TrueAsync(async () => await IsDetailedAsync(first, Ada) && await IsDetailedAsync(second, Ada), TimeSpan.FromSeconds(5));
        Assert.All([await IsDetailedAsync(first, Ben), await IsDetailedAsync(second, Ben)], Assert.False);
        Assert.Equal(TimeSpan.FromHours(1), await test.ScalarAsync("SELECT expires_at - created_at FROM portaqor.log_switch"));

        // Nobody can look at one person without a trace.
        Assert.Equal($"staff|command|log.detail|contact|{Ada}|succeeded", await test.ScalarAsync(
            "SELECT concat_ws('|', originator_kind, originator_name, operation, record_table, record_id, outcome) FROM portaqor.audit_entry"));

        (code, output) = await second.RunAsync("log", "detail", "end", output.Trim().Split(' ')[^1]);
        Assert.Equal((0, "Detailed logging is off."), (code, output.Trim()));
        await Eventually.TrueAsync(async () => !await IsDetailedAsync(first, Ada) && !await IsDetailedAsync(second, Ada), TimeSpan.FromSeconds(5));
        Assert.Equal("log.end", await test.ScalarAsync("SELECT operation FROM portaqor.audit_entry ORDER BY id DESC LIMIT 1"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task A_lower_limit_applies_to_commands_and_switches_from_an_older_configuration(int hours)
    {
        await using var product = await Product.StartAsync(postgres, Register, new()
        {
            Settings = new Dictionary<string, string?> { ["Portaqor:Diagnostics:MaxDetailHours"] = hours.ToString(System.Globalization.CultureInfo.InvariantCulture) },
        });
        product.Dataverse.Add("contact", Ada, new { fullname = "Ada" });
        using var test = new TestDatabase(product.Database);
        Assert.Equal(Hosting.CommandLine.UsageError, (await product.RunAsync("log", "detail", "operation", "greet", "--hours", "3")).Code);
        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.log_switch"));

        await test.ExecuteAsync("""
            INSERT INTO portaqor.log_switch (id, kind, value, created_by, created_at, expires_at)
            VALUES (gen_random_uuid(), 'operation', 'greet', 'command', now() - interval '3 hours', now() + interval '1 hour')
            """);
        await product.Services.GetRequiredService<LogSwitches>().ReadAsync(test.Database, TestContext.Current.CancellationToken);
        Assert.False(await IsDetailedAsync(product, Ada));
        if (hours > 0)
        {
            Assert.Equal(0, (await product.RunAsync("log", "detail", "operation", "greet", "--hours", "2")).Code);
            await Eventually.TrueAsync(() => IsDetailedAsync(product, Ada));
        }
    }

    [Fact]
    public async Task It_ends_by_itself_also_when_the_database_is_away()
    {
        var direct = new Npgsql.NpgsqlConnectionStringBuilder(await Schema.CreateDatabaseAsync(postgres));
        await using var proxy = new CutConnection(direct.Port);
        await using var product = await StartAsync(new Npgsql.NpgsqlConnectionStringBuilder(direct.ConnectionString) { Port = proxy.Port, Timeout = 2 }.ConnectionString);
        await using var second = await product.StartAnotherAsync();
        var unit = product.Services.GetRequiredService<WorkUnits>().Begin();
        product.Services.GetRequiredService<ILogSwitches>().Add(unit, new LogSwitch(Guid.CreateVersion7(), LogSwitchKind.Operation, "greet", null, "test", TimeSpan.FromSeconds(3)));
        await unit.CommitAsync(TestContext.Current.CancellationToken);

        await Eventually.TrueAsync(async () => await IsDetailedAsync(product, Ben) && await IsDetailedAsync(second, Ben), TimeSpan.FromSeconds(3));
        proxy.IsDown = true;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.All([await IsDetailedAsync(product, Ben), await IsDetailedAsync(second, Ben)], Assert.False);
        }
        finally
        {
            // Both hosts inspect the database for leaked secrets during disposal.
            proxy.IsDown = false;
        }
    }

    [Fact]
    public async Task One_operation_one_job_type_or_one_job_can_be_chosen()
    {
        var go = new TaskCompletionSource();
        await using var product = await Product.StartAsync(postgres, p =>
        {
            Register(p);
            p.Operation<Greeting, None>("other").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Logs(input => new { input.Text }).Handle((_, _, _) => Task.FromResult(None.Value));
            foreach (var type in Types)
            {
                p.Job<Greeting, None>(type).WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Handle(async (context, input, cancellationToken) =>
                {
                    if (type == "export") await go.Task;
                    await context.StepAsync("step-of-" + input.Text, (_, _) => Task.FromResult(new Greeting("done")), cancellationToken);
                    return None.Value;
                });
            }
        });
        product.Dataverse.Add("contact", Ada, new { fullname = "Ada" });
        using var test = new TestDatabase(product.Database);

        Assert.Equal(0, (await product.RunAsync("log", "detail", "operation", "greet", "--dataverse-environment", "main", "--hours", "24")).Code);
        await Eventually.TrueAsync(() => IsDetailedAsync(product, Ada));
        Assert.False(await IsDetailedAsync(product, Ada, "operations/other"));

        Assert.Equal(0, (await product.RunAsync("log", "detail", "job", "import")).Code);
        await Eventually.TrueAsync(async () =>
        {
            await SendAsync(product, Ada, "jobs/import", "known-type");
            return product.Logs.Entries.Any(entry => entry.Contains("step-of-known-type", StringComparison.Ordinal));
        });

        await SendAsync(product, Ada, "jobs/export", "quiet");
        await SendAsync(product, Ada, "jobs/export", "chosen");
        await Eventually.TrueAsync(async () => await test.ScalarAsync("SELECT count(*) FROM portaqor.job WHERE job_type = 'export' AND state = 'running'") is 2L);
        var id = (Guid)(await test.ScalarAsync("SELECT id FROM portaqor.job WHERE job_type = 'export' AND input::text LIKE '%chosen%'"))!;
        Assert.Equal(0, (await product.RunAsync("log", "detail", "job", id.ToString())).Code);
        await Eventually.TrueAsync(async () => await test.ScalarAsync("SELECT count(*) FROM portaqor.log_switch") is 3L);
        await product.Services.GetRequiredService<LogSwitches>().ReadAsync(test.Database, TestContext.Current.CancellationToken);
        go.SetResult();
        await Eventually.TrueAsync(async () => await test.ScalarAsync("SELECT count(*) FROM portaqor.job WHERE job_type = 'export' AND state = 'succeeded'") is 2L);

        Assert.Contains(product.Logs.Entries, entry => entry.Contains("step-of-chosen", StringComparison.Ordinal));
        Assert.DoesNotContain(product.Logs.Entries, entry => entry.Contains("step-of-quiet", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Only_a_field_that_the_registration_names_is_logged()
    {
        await using var product = await Product.StartAsync(postgres, p =>
        {
            p.Operation<Letter, None>("silent").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle((_, _, _) => Task.FromResult(None.Value));
            p.Operation<Letter, None>("talkative").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Logs(input => new { input.Subject }).Handle((_, _, _) => Task.FromResult(None.Value));
        });
        product.Dataverse.Add("contact", Ada, new { fullname = "Ada" });
        var input = new Letter("marked-subject", "marked-text");

        foreach (var operation in Operations) await SendAsync(product, Ada, "operations/" + operation, input);
        Assert.DoesNotContain("marked-", product.Logs.ToString(), StringComparison.Ordinal);

        Assert.Equal(0, (await product.RunAsync("log", "detail", "contact", Ada.ToString())).Code);
        await Eventually.TrueAsync(async () =>
        {
            foreach (var operation in Operations) await SendAsync(product, Ada, "operations/" + operation, input);
            return product.Logs.ToString().Contains("marked-subject", StringComparison.Ordinal);
        });
        Assert.DoesNotContain("marked-text", product.Logs.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(product.Logs.Entries, entry => entry.Contains("marked-", StringComparison.Ordinal) && entry.Contains("operation silent", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("--hours is a number from 1 to 24.", "contact", "0c000000-0000-4000-8000-0000000000a1", "--hours", "25")]
    [InlineData("--hours is a number from 1 to 24.", "contact", "0c000000-0000-4000-8000-0000000000a1", "--hours", "0")]
    [InlineData("The ID of the contact is not a GUID.", "contact", "ada@example.com")]
    [InlineData("There is no operation with the name 'greeet'.", "operation", "greeet")]
    [InlineData("There is no job with the name 'greet'.", "job", "greet")]
    [InlineData("Choose contact, operation or job.", "everything", "x")]
    public async Task A_wrong_command_switches_nothing_on(string message, params string[] arguments)
    {
        await using var product = await Product.BuildAsync(postgres, Register);
        using var test = new TestDatabase(product.Database);

        var (code, output) = await product.RunAsync(["log", "detail", .. arguments]);

        Assert.Equal(Hosting.CommandLine.UsageError, code);
        Assert.Contains(message, output, StringComparison.Ordinal);
        Assert.Equal(0L, await test.ScalarAsync("SELECT count(*) FROM portaqor.log_switch"));
    }

    /// <summary>The input stands in the log only with details.</summary>
    private static async Task<bool> IsDetailedAsync(Product product, Guid contact, string path = "operations/greet")
    {
        var mark = Guid.NewGuid().ToString("N");
        await SendAsync(product, contact, path, mark);
        return product.Logs.Entries.Any(entry => entry.Contains(mark, StringComparison.Ordinal));
    }

    private static Task SendAsync(Product product, Guid contact, string path, string text) => SendAsync(product, contact, path, new Greeting(text));

    private static async Task SendAsync<TInput>(Product product, Guid contact, string path, TInput input)
    {
        using var client = product.Client(contact);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/customers/" + path) { Content = JsonContent.Create(input) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var answer = await client.SendAsync(request, TestContext.Current.CancellationToken);
        answer.EnsureSuccessStatusCode();
    }

    private Task<Product> StartAsync(string? database = null) => Product.StartAsync(postgres, Register, new()
    {
        Database = database,
        Prepare = site =>
        {
            site.Dataverse.Add("contact", Ada, new { fullname = "Ada" });
            site.Dataverse.Add("contact", Ben, new { fullname = "Ben" });
        },
    });

    private static void Register(PortaqorBuilder p) =>
        p.Operation<Greeting, None>("greet").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Logs(input => new { input.Text }).Handle((_, _, _) => Task.FromResult(None.Value));

    private sealed record Greeting(string Text);

    private sealed record Letter(string Subject, string Text);
}
