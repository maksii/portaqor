using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Portaqor.TestKit.Tests;

/// <summary>The published test host, used as an application uses it: only through public members.</summary>
public sealed class PortaqorTestHostTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly PortaqorTestOptions Orders = new()
    {
        Prepare = (dataverse, site) =>
        {
            dataverse.Table("smp_Order", t => t.Text("smp_Note"), name: "smp_Name");
            site.Permission("Orders", "smp_order", Scope.Global, Rights.Read | Rights.Write, [site.Role("Order Reader")]);
        },
    };

    [Theory]
    [InlineData(DataModel.Standard)]
    [InlineData(DataModel.Enhanced)]
    public async Task A_page_calls_starts_and_follows_with_the_rights_of_its_contact(DataModel model)
    {
        await using var env = await PortaqorTestHost.StartAsync(p => p.Add<OrderModule>(), Orders with { DataModel = model }, Cancel);
        // The registration names this role, and nobody else had to add it.
        var ada = env.Dataverse.Contact("Ada Example", role: "Order Manager");
        var bob = env.Dataverse.Contact("Bob Sample");
        var order = env.Dataverse.Add("smp_order", new { smp_name = "O-1" });
        var page = env.PageClient(ada);

        await using var live = await page.FollowAsync("orders", "all", Cancel);
        Assert.False(live.IsRefused);
        await page.CallAsync<None>("order.rename", new { orderId = order, name = "O-2" }, Cancel);
        Assert.Equal("O-2", env.Dataverse.Find("smp_order", order)!["smp_name"]);
        Assert.Equal("orders", (await live.NextAsync("changed", Cancel)).Data.GetProperty("scope").GetString());

        var job = await page.StartJobAsync("order.copy", new CopyOrder(order), Cancel);
        await using var progress = await job.FollowAsync(Cancel);
        await job.WaitAsync(JobState.Waiting, Cancel);
        await job.SendAsync("approval", new Approval("fine"), Cancel);
        Assert.Equal("O-2 fine", (await job.ResultAsync<Copied>(Cancel)).Name);
        Assert.Equal(job.Id, (await progress.NextAsync("job", Cancel)).Data.GetProperty("id").GetGuid());

        // Another contact has no role, and gets it without a wait.
        var other = env.PageClient(bob);
        var refused = await Assert.ThrowsAsync<PageException>(() => other.CallAsync<None>("order.rename", new { orderId = order, name = "Mine" }, Cancel));
        Assert.Equal((HttpStatusCode.Forbidden, "denied"), (refused.Status, refused.Code));
        await using (var nothing = await other.FollowAsync("orders", "all", Cancel)) Assert.True(nothing.IsRefused);
        env.Site.Assign(bob, env.Dataverse.Rows(model is DataModel.Standard ? "adx_webrole" : "powerpagecomponent")
            .Single(row => row[model is DataModel.Standard ? "adx_name" : "name"] as string == "Order Manager").Id);
        await other.CallAsync<None>("order.rename", new { orderId = order, name = "O-3" }, Cancel);

        env.AssertNotStored("Ada Example");
    }

    [Fact]
    public async Task A_job_that_ends_differently_says_how()
    {
        await using var env = await PortaqorTestHost.StartAsync(p => p.Add<OrderModule>(), Orders, Cancel);
        var page = env.PageClient(env.Dataverse.Contact("Ada", role: "Order Manager"));
        var job = await page.StartJobAsync("order.copy", new CopyOrder(env.Dataverse.Add("smp_order", new { smp_name = "O-1" })), Cancel);
        await job.WaitAsync(JobState.Waiting, Cancel);
        await job.CancelAsync(Cancel);
        await job.WaitAsync(JobState.Cancelled, Cancel);
        var error = await Assert.ThrowsAsync<PortaqorTestException>(() => job.WaitAsync(JobState.Succeeded, Cancel));
        Assert.Contains("is Cancelled", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_visitor_reads_the_own_job()
    {
        await using var env = await PortaqorTestHost.StartAsync(p => p.Job<None, Copied>("greet").WithoutRecord("test").Allow(Rule.Custom<Everybody>())
            .Public(new PublicLimits(4, 10, 100, 100), _ => "all").StartableByPages()
            .Handle((_, _, _) => Task.FromResult(new Copied("Hello"))), null, Cancel);
        var job = await env.PageClient().StartJobAsync("greet", cancellationToken: Cancel);
        Assert.Equal("Hello", (await job.ResultAsync<Copied>(Cancel)).Name);
    }

    [Fact]
    public async Task Stored_text_is_found_in_every_kind_of_column()
    {
        await using var env = await PortaqorTestHost.StartAsync(p => p.Add<OrderModule>(), Orders, Cancel);
        env.AssertNotStored("Zoë \"Z\" <Quill>");
        await using (var database = NpgsqlDataSource.Create(env.ConnectionString))
        {
            // The product has no reason to store it, so the test does.
            await using var command = database.CreateCommand("""
                CREATE TABLE portaqor.sample (as_text text, as_json jsonb, as_bytes bytea);
                INSERT INTO portaqor.sample VALUES ('to zoë "z" <quill>!', '{"a":[{"b":"Zoë \"Z\" <Quill>"}]}', convert_to('Zoë "Z" <Quill>', 'UTF8'))
                """);
            await command.ExecuteNonQueryAsync(Cancel);
        }

        var error = Assert.Throws<PortaqorTestException>(() => env.AssertNotStored("Zoë \"Z\" <Quill>"));
        Assert.EndsWith("is stored in portaqor.sample.as_bytes, portaqor.sample.as_json, portaqor.sample.as_text.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Settings_and_services_can_be_replaced_and_the_database_goes_with_the_host()
    {
        var env = await PortaqorTestHost.StartAsync(p => p.Add<OrderModule>(), Orders with { Services = services => services.AddSingleton(new Copied("mine")) }, Cancel);
        Assert.Equal("mine", env.Services.GetRequiredService<Copied>().Name);
        Assert.NotEmpty(env.Logs);
        await env.DisposeAsync();
        await using (var database = NpgsqlDataSource.Create($"{env.ConnectionString};Pooling=false"))
            Assert.Equal("3D000", (await Assert.ThrowsAsync<PostgresException>(async () => await database.OpenConnectionAsync(Cancel))).SqlState);

        var wrong = Orders with { Settings = new Dictionary<string, string?> { ["Portaqor:Sites:customers:Issuer"] = null } };
        Assert.Contains("Issuer", (await Assert.ThrowsAnyAsync<Exception>(() => PortaqorTestHost.StartAsync(p => p.Add<OrderModule>(), wrong, Cancel))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_server_of_the_user_gets_its_databases_back()
    {
        await using var server = await TemporaryPostgres.StartAsync(null, "", Cancel);
        await using var database = NpgsqlDataSource.Create(server.ConnectionString);
        await using (var env = await PortaqorTestHost.StartAsync(p => p.Add<OrderModule>(), Orders with { Postgres = server.ConnectionString }, Cancel))
            Assert.Equal(2L, await CountAsync());
        // The template serves the next test. It goes with the process.
        Assert.Equal(1L, await CountAsync());

        async Task<object?> CountAsync()
        {
            await using var command = database.CreateCommand("SELECT count(*) FROM pg_database WHERE datname LIKE 'portaqor_test_%'");
            return await command.ExecuteScalarAsync(Cancel);
        }
    }

    [Fact]
    public async Task An_unknown_role_names_those_that_exist()
    {
        await using var dataverse = new FakeDataverse();
        dataverse.Site("customers", DataModel.Enhanced).Role("Reader");
        Assert.Contains("There are: ", Assert.Throws<ArgumentException>(() => dataverse.Contact("Ada", role: "Writer")).Message, StringComparison.Ordinal);
        Assert.Equal("Lovelace", dataverse.Find("contact", dataverse.Contact("Ada King Lovelace", "Reader", new { mobilephone = "1" }))!["lastname"]);
            }
}

public sealed class OrderModule : IPortaqorModule
{
    public void Register(PortaqorBuilder p)
    {
        p.Operation<RenameOrder, None>("order.rename")
            .OnRecord("smp_order", input => input.OrderId, Privilege.Write).Allow(Rule.Roles("Order Manager")).Writes("smp_name")
            .Handle(async (context, input, cancel) =>
            {
                await context.Record.UpdateAsync(new { smp_name = input.Name }, cancel);
                await context.Live.ChangedAsync("orders", "all", cancel);
                return None.Value;
            });
        p.Job<CopyOrder, Copied>("order.copy")
            .OnRecord("smp_order", input => input.OrderId, Privilege.Read).Allow(Rule.Roles("Order Manager")).Reads("smp_name").Input<Approval>("approval").StartableByPages()
            .Handle(async (context, input, cancel) =>
            {
                var order = await context.StepAsync("read", (_, token) => context.Record.ReadAsync<OrderRow>(token), cancel);
                var answer = await context.WaitForAsync<Approval>("approval", TimeSpan.FromHours(1), cancel);
                return new Copied($"{order.Name} {answer.Value.Text}");
            });
        p.Scope("orders").WithoutRecord("One list for all.").Allow(Rule.Roles("Order Manager"));
    }
}

public sealed record RenameOrder(Guid OrderId, string Name);

public sealed record CopyOrder(Guid OrderId);

public sealed record Approval(string Text);

public sealed record Copied(string Name);

public sealed record OrderRow([property: System.Text.Json.Serialization.JsonPropertyName("smp_name")] string Name);

public sealed class Everybody : IAccessEvaluator
{
    public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) => Task.FromResult(AccessAnswer.Allow());
}
