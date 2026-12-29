using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Portaqor.Echo;
using Portaqor.Hosting;
using Portaqor.IntegrationTests.Echo;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Storage;

/// <summary>What Storage does in a running service.</summary>
public sealed class InstanceTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_first_stream_after_ready_opens_even_when_the_reader_started_late()
    {
        // Keep the reader off the CPU until the host has finished every other startup check.
        await using var product = await Product.StartAsync(postgres, _ => { }, new() { Without = [typeof(EventReader)] });
        using var client = product.Client(product.Dataverse.Add("contact", new { fullname = "Test contact" }));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/health/started"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await StatusAsync(client, "/health/ready"));

        using var reader = ActivatorUtilities.CreateInstance<EventReader>(product.Services);
        await reader.StartAsync(Token);
        try
        {
            await Eventually.TrueAsync(async () => await StatusAsync(client, "/health/ready") == HttpStatusCode.OK);
            await using var stream = await PageStream.OpenAsync(client, "customers", new { });
            Assert.Equal(HttpStatusCode.OK, stream.Status);
            await stream.UntilAsync("ready");
        }
        finally
        {
            await reader.StopAsync(Token);
        }
    }

    [Fact]
    public async Task A_worker_is_ready_without_an_event_reader()
    {
        await using var product = await Product.StartAsync(postgres, _ => { }, new()
        {
            Settings = new Dictionary<string, string?> { ["Portaqor:Workers:Roles:0"] = "Worker" },
        });
        using var client = product.Client();
        Assert.Null(product.Services.GetRequiredService<LiveStreams>().State);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/health/ready"));
    }

    [Fact]
    public async Task Each_instance_has_a_row_and_knows_the_slots_of_all()
    {
        await using var first = await Product.StartAsync(postgres, _ => { }, new() { Settings = new Dictionary<string, string?> { ["Portaqor:Workers:Count"] = "3" } });
        using var test = new TestDatabase(first.Database);
        var instance = first.Services.GetRequiredService<IInstance>();
        await Eventually.TrueAsync(async () => await test.ScalarAsync("SELECT health ->> 'postgresql' FROM portaqor.instance WHERE id = $1", Uuid(instance.Id)) is not null);
        Assert.Equal(3, instance.LivingSlots);
        // Here the test program is the host.
        Assert.Equal(ProductVersion.Host, await test.ScalarAsync("SELECT host_version FROM portaqor.instance WHERE id = $1", Uuid(instance.Id)));
        Assert.NotNull(ProductVersion.Host);

        await using (var second = await first.StartAnotherAsync())
        {
            await Eventually.TrueAsync(async () => await test.ScalarAsync("SELECT count(*) FROM portaqor.instance WHERE stopped_at IS NULL") is 2L);
            Assert.Equal(6, second.Services.GetRequiredService<IInstance>().LivingSlots);
            await second.StopAsync();
        }

        Assert.Equal(1L, await test.ScalarAsync("SELECT count(*) FROM portaqor.instance WHERE stopped_at IS NOT NULL"));
        using var health = JsonDocument.Parse((string)(await test.ScalarAsync("SELECT health::text FROM portaqor.instance WHERE id = $1", Uuid(instance.Id)))!);
        Assert.Equal(1, health.RootElement.GetProperty("postgresql").GetProperty("available").GetInt32());
    }

    [Fact]
    public async Task Keys_for_page_tokens_are_shared_by_instances_that_start_together()
    {
        var options = new ProductOptions { Without = [typeof(InstanceService)] };
        await using var first = await Product.BuildAsync(postgres, _ => { }, options);
        await using var second = await Product.BuildAsync(postgres, _ => { }, options with { Database = first.Database, Sites = first.Sites });
        using var test = new TestDatabase(first.Database);
        var protectors = new[] { first, second }.Select(product => product.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test")).ToList();

        var texts = await Task.WhenAll(protectors.Select(protector => Task.Run(() => protector.Protect("text"))));

        Assert.All(texts, text => Assert.All(protectors, protector => Assert.Equal("text", protector.Unprotect(text))));
        // Two keys would look the same for the first minute only, while both still ask for keys that they do not know.
        Assert.Equal(1L, await test.ScalarAsync("SELECT count(*) FROM portaqor.protection_key"));
    }

    [Fact]
    public async Task Without_a_database_the_service_is_alive_but_not_ready_and_becomes_ready_later()
    {
        var direct = new NpgsqlConnectionStringBuilder(await Schema.CreateDatabaseAsync(postgres));
        await using var proxy = new CutConnection(direct.Port) { IsDown = true };
        await using var product = await Product.StartAsync(postgres, p =>
            p.Operation<Greeting, Greeting>("echo").WithoutRecord("Only returns its input.").Allow(Rule.SignedIn()).ReadOnly().Handle((_, input, _) => Task.FromResult(input)), new()
        {
            Database = new NpgsqlConnectionStringBuilder(direct.ConnectionString) { Port = proxy.Port, Timeout = 2 }.ConnectionString,
        });
        using var client = product.Client(product.Dataverse.Add("contact", new { fullname = "Test contact" }));

        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/health/live"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await StatusAsync(client, "/health/ready"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await StatusAsync(client, "/health/dependencies"));

        proxy.IsDown = false;
        await Eventually.TrueAsync(async () => await StatusAsync(client, "/health/ready") == HttpStatusCode.OK, TimeSpan.FromSeconds(20));

        // An answer is shared for two seconds.
        await Eventually.TrueAsync(async () => await StatusAsync(client, "/health/dependencies") == HttpStatusCode.OK);
        Assert.Equal("""{"dataverse":"available","postgresql":"available"}""", await client.GetStringAsync(new Uri("/health/dependencies", UriKind.Relative), Token));

        // Later it stays ready: a restart would not help.
        proxy.IsDown = true;
        await Eventually.TrueAsync(async () => await StatusAsync(client, "/health/dependencies") == HttpStatusCode.ServiceUnavailable);
        using (var answer = await client.GetAsync(new Uri("/health/dependencies", UriKind.Relative), Token))
            Assert.Equal("""{"dataverse":"available","postgresql":"unavailable"}""", await answer.Content.ReadAsStringAsync(Token));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/health/ready"));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/health/live"));
        using (var read = await client.PostAsJsonAsync("/v1/customers/operations/echo", new Greeting("hello"), Token))
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        proxy.IsDown = false;
        // Nobody calls, and still the instance notices it.
        await Eventually.TrueAsync(() => product.Services.GetRequiredService<IDatabase>().IsAvailable);
    }

    [Fact]
    public async Task A_start_without_a_database_neither_waits_for_the_keys_of_page_tokens_nor_complains_about_them()
    {
        var direct = new NpgsqlConnectionStringBuilder(await Schema.CreateDatabaseAsync(postgres));
        await using var proxy = new CutConnection(direct.Port) { IsDown = true };
        await using var product = await Product.StartAsync(postgres, _ => { }, new()
        {
            Database = new NpgsqlConnectionStringBuilder(direct.ConnectionString) { Port = proxy.Port, Timeout = 2 }.ConnectionString,
        });

        Assert.DoesNotContain(product.Logs.Entries, entry => entry.Contains("DataProtection", StringComparison.Ordinal));

        // They are read when a page token is first needed.
        proxy.IsDown = false;
        var protector = product.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test");
        Assert.Equal("text", protector.Unprotect(protector.Protect("text")));
    }

    [Fact]
    public async Task A_service_on_an_empty_database_does_not_start()
    {
        var exception = await Assert.ThrowsAsync<PortaqorStartupException>(async () => await Product.StartAsync(postgres, _ => { }, new() { Database = await postgres.CreateDatabaseAsync() }));

        Assert.Contains("The database has no schema for Portaqor. Run the command: upgrade", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_development_environment_can_upgrade_itself()
    {
        await using var product = await Product.StartAsync(postgres, _ => { }, new()
        {
            Database = await postgres.CreateDatabaseAsync(),
            EnvironmentName = Environments.Development,
            Settings = new Dictionary<string, string?> { ["Portaqor:Database:AutoUpgrade"] = "true" },
        });
        using var client = product.Client();

        await Eventually.TrueAsync(async () => await StatusAsync(client, "/health/ready") == HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_commands_upgrade_and_check_work_on_a_new_database()
    {
        await using var product = await Product.BuildAsync(postgres, _ => { }, new() { Database = await postgres.CreateDatabaseAsync() });

        var (code, output) = await product.RunAsync("check");
        Assert.Equal(1, code);
        Assert.Contains("error: The database has no schema for Portaqor. Run the command: upgrade", output, StringComparison.Ordinal);

        Assert.Equal(
            (0, string.Concat(Migration.All.Select(migration => $"{migration.Name} is applied.{Environment.NewLine}")) + $"The database has version {Migration.Newest}.{Environment.NewLine}"),
            await product.RunAsync("upgrade"));
        Assert.Equal(CommandLine.UsageError, (await product.RunAsync("upgrade", "--force")).Code);

        (code, output) = await product.RunAsync("check");
        Assert.DoesNotContain("The database", output, StringComparison.Ordinal);
    }

    private static NpgsqlParameter<Guid> Uuid(Guid value) => new() { TypedValue = value };

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, string path)
    {
        using var answer = await client.GetAsync(new Uri(path, UriKind.Relative), Token);
        return answer.StatusCode;
    }
}
