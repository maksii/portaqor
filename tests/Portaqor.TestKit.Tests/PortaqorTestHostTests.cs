using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
    public async Task Enhanced_storage_uses_standard_permissions_by_default() =>
        await CheckTablePermissionsAsync(new PortaqorTestOptions { DataModel = DataModel.Enhanced });

    [Fact]
    public async Task Enhanced_authorization_enables_baseline_and_creation_without_extra_settings() =>
        await CheckTablePermissionsAsync(new PortaqorTestOptions { EnhancedAuthorization = true });

    [Fact]
    public async Task Enhanced_authorization_can_act_as_the_mapped_user() =>
        await CheckTablePermissionsAsync(new PortaqorTestOptions
        {
            DataModel = DataModel.Enhanced, EnhancedAuthorization = true,
            Settings = new Dictionary<string, string?> { ["Portaqor:Sites:customers:ActAs"] = "PortalUser" },
        });

    [Fact]
    public async Task An_explicit_standard_site_cannot_enable_enhanced_authorization()
    {
        var options = new PortaqorTestOptions { DataModel = DataModel.Standard, EnhancedAuthorization = true };
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PortaqorTestHost.StartAsync(_ => { }, options, Cancel));
        Assert.Contains("DataModel.Enhanced", error.Message, StringComparison.Ordinal);
    }

    private static async Task CheckTablePermissionsAsync(PortaqorTestOptions options)
    {
        await using var env = await PortaqorTestHost.StartAsync(p =>
        {
            p.Operation<CopyOrder, None>("read").OnRecord("smp_order", input => input.OrderId, Privilege.Read)
                .Allow(Rule.Baseline()).Reads("smp_name").ReadOnly().Handle(async (context, _, token) =>
                {
                    await context.Record.ReadAsync<OrderName>(token);
                    return None.Value;
                });
            p.Operation<CopyOrder, None>("preview").OnRecord("smp_order", input => input.OrderId, Privilege.Read)
                .Allow(Rule.All(Rule.Baseline(), Rule.MayCreate("smp_task"))).ReadOnly().Handle((_, _, _) => Task.FromResult(None.Value));
        }, options with
        {
            Prepare = (dataverse, site) =>
            {
                dataverse.Table("smp_Order", _ => { }, name: "smp_Name");
                dataverse.Table("smp_Task", _ => { }, name: "smp_Name");
                var editor = site.Role("Editor");
                var creator = site.Role("Creator");
                site.Permission("Read orders", "smp_order", Scope.Global, Rights.Read, [site.Role("Reader"), editor, creator]);
                site.Permission("Create tasks", "smp_task", Scope.Global, Rights.Create, [editor, creator]);
                site.Permission("Read tasks", "smp_task", Scope.Global, Rights.Read, [editor]);
            },
        }, Cancel);
        var input = new CopyOrder(env.Dataverse.Add("smp_order", new { smp_name = "O-1" }));
        var editor = env.PageClient(env.Dataverse.Contact("Ada", "Editor"));
        var reader = env.PageClient(env.Dataverse.Contact("Bob", "Reader"));
        var stranger = env.PageClient(env.Dataverse.Contact("Eve"));
        var creator = env.PageClient(env.Dataverse.Contact("Zoe", "Creator"));
        Assert.Equal(DataModel.Enhanced, env.Site.Model);
        Assert.Equal(options.EnhancedAuthorization ? 4 : 0, env.Dataverse.Rows("powerpagesusermapping").Count);
        await reader.CallAsync<None>("read", input, Cancel);
        await editor.CallAsync<None>("preview", input, Cancel);
        var noRead = await Assert.ThrowsAsync<PageException>(() => stranger.CallAsync<None>("read", input, Cancel));
        var noCreate = await Assert.ThrowsAsync<PageException>(() => reader.CallAsync<None>("preview", input, Cancel));
        Assert.Equal(HttpStatusCode.Forbidden, noRead.Status);
        Assert.Equal(HttpStatusCode.Forbidden, noCreate.Status);
        // Enhanced authorization also requires Read on the new row.
        if (options.EnhancedAuthorization)
            Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<PageException>(() => creator.CallAsync<None>("preview", input, Cancel))).Status);
        else await creator.CallAsync<None>("preview", input, Cancel);
        if (options.Settings.Count != 0)
            Assert.Contains(env.Dataverse.Requests.For("smp_order"), request =>
                env.Dataverse.Rows("powerpagesusermapping").Any(mapping => mapping.LookupId("systemuser") == request.ActingUser));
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
    public async Task Another_instance_takes_a_job_at_once_when_its_worker_is_lost()
    {
        var runs = new ConcurrentQueue<string>();
        await using var env = await PortaqorTestHost.StartAsync(p => p.Job<None, Copied>("copy").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages()
            .Handle(async (context, _, cancel) =>
            {
                await context.StepAsync("copy-lines", (_, _) => { runs.Enqueue($"step {context.Attempt}"); return Task.FromResult(1); }, cancel);
                runs.Enqueue($"after {context.Attempt}");
                if (context.Attempt == 1) await Task.Delay(Timeout.Infinite, cancel);
                return new Copied($"attempt {context.Attempt}");
            }), null, Cancel);
        await using var other = await env.StartAnotherAsync(Cancel);
        Assert.NotEqual(env.Url, other.Url);
        var job = await env.PageClient(env.Dataverse.Contact("Ada")).StartJobAsync("copy", cancellationToken: Cancel);
        await Eventually.PassesAsync(() => Task.FromResult(runs.Contains("after 1") ? 0 : throw new InvalidOperationException("The job has not come to its long part.")));

        var watch = Stopwatch.StartNew();
        await env.LoseWorkerAsync(job.Id, Cancel);
        Assert.Equal("attempt 2", (await job.ResultAsync<Copied>(Cancel)).Name);
        // Without help it takes the minute of the lease.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"It took {watch.Elapsed}.");
        Assert.Equal(["step 1", "after 1", "after 2"], runs);
        Assert.Equal(2, await WorkersOfAsync(env, job.Id));
        await Assert.ThrowsAsync<PortaqorTestException>(() => env.LoseWorkerAsync(job.Id, Cancel));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_worker_is_lost_right_after_a_step(int instances)
    {
        var runs = new ConcurrentQueue<string>();
        await using var env = await PortaqorTestHost.StartAsync(p => p.Job<None, Copied>("copy").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages()
            .Handle(async (context, _, cancel) =>
            {
                foreach (var step in new[] { "copy-lines", "copy-totals" })
                    await context.StepAsync(step, (_, _) => { runs.Enqueue($"{step} {context.Attempt}"); return Task.FromResult(1); }, cancel);
                return new Copied($"attempt {context.Attempt}");
            }), null, Cancel);
        if (instances == 2) await env.StartAnotherAsync(Cancel);
        env.LoseWorkerAfter("copy-lines");
        var page = env.PageClient(env.Dataverse.Contact("Ada"));
        var job = await page.StartJobAsync("copy", cancellationToken: Cancel);
        Assert.Equal("attempt 2", (await job.ResultAsync<Copied>(Cancel)).Name);
        Assert.Equal(["copy-lines 1", "copy-totals 2"], runs);
        Assert.Equal(instances, await WorkersOfAsync(env, job.Id));

        // Once, so the next job is left alone.
        Assert.Equal("attempt 1", (await (await page.StartJobAsync("copy", cancellationToken: Cancel)).ResultAsync<Copied>(Cancel)).Name);
    }

    [Fact]
    public async Task Two_workers_can_lose_the_same_job_in_succession()
    {
        var runs = new ConcurrentQueue<string>();
        await using var env = await PortaqorTestHost.StartAsync(p => p.Job<None, Copied>("copy").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Attempts(3)
            .Handle(async (context, _, cancel) =>
            {
                foreach (var step in new[] { "lines", "totals" })
                    await context.StepAsync(step, (_, _) => { runs.Enqueue($"{step} {context.Attempt}"); return Task.FromResult(1); }, cancel);
                return new Copied($"attempt {context.Attempt}");
            }), null, Cancel);
        await using var other = await env.StartAnotherAsync(Cancel);
        env.LoseWorkerAfter("lines");
        other.LoseWorkerAfter("totals");
        var job = await env.PageClient(env.Dataverse.Contact("Ada")).StartJobAsync("copy", cancellationToken: Cancel);
        Assert.Equal("attempt 3", (await job.ResultAsync<Copied>(Cancel).WaitAsync(TimeSpan.FromSeconds(4), Cancel)).Name);
        Assert.Equal(["lines 1", "totals 2"], runs);
        Assert.Equal(2, await WorkersOfAsync(env, job.Id));
    }

    [Fact]
    public async Task A_page_sends_and_gets_files()
    {
        await using var env = await PortaqorTestHost.StartAsync(p =>
        {
            p.Operation<None, Copied>("measure").WithoutRecord("test").Allow(Rule.SignedIn()).AcceptsFile(1, ".txt").Handle(async (context, _, cancel) => new Copied(await ReadAsync(context.File, cancel)));
            p.Job<None, Copied>("import").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().AcceptsFile(1, ".txt")
                .Handle(async (context, _, cancel) => new Copied(await ReadAsync(context.File, cancel)));
            p.Operation<None, OutgoingFile>("export").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly()
                .Handle((_, _, _) => Task.FromResult(new OutgoingFile("Größe 1.txt", "text/plain", new MemoryStream("content"u8.ToArray()))));
        }, null, Cancel);
        var page = env.PageClient(env.Dataverse.Contact("Ada"));
        var file = new PageFile("lines.txt", "two lines"u8.ToArray());
        Assert.Equal("lines.txt: two lines", (await page.CallAsync<Copied>("measure", null, file, Cancel)).Name);
        Assert.Equal("lines.txt: two lines", (await (await page.StartJobAsync("import", null, file, Cancel)).ResultAsync<Copied>(Cancel)).Name);
        var got = await page.DownloadAsync("export", cancellationToken: Cancel);
        Assert.Equal(("Größe 1.txt", "content"), (got.Name, System.Text.Encoding.UTF8.GetString(got.Content)));

        static async Task<string> ReadAsync(IncomingFile file, CancellationToken cancel)
        {
            using var reader = new StreamReader(await file.OpenReadAsync(cancel));
            return $"{file.Name}: {await reader.ReadToEndAsync(cancel)}";
        }
    }

    [Fact]
    public async Task Host_timeouts_and_log_limits_are_checked_before_starting_any_server()
    {
        var options = Orders with { Postgres = "never-used" };
        foreach (var invalid in new[]
        {
            options with { StartupTimeout = TimeSpan.Zero }, options with { EventTimeout = TimeSpan.MaxValue },
            options with { LogLimit = -1 }, options with { MinimumLogLevel = (LogLevel)100 },
        })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => PortaqorTestHost.StartAsync(_ => { }, invalid, Cancel));
    }

    [Fact]
    public async Task An_application_that_never_starts_is_cancelled_at_its_own_deadline()
    {
        var options = Orders with { StartupTimeout = TimeSpan.FromSeconds(1), Services = services => services.AddHostedService<BlockedService>() };
        var error = await Assert.ThrowsAsync<PortaqorTestException>(() => PortaqorTestHost.StartAsync(_ => { }, options, Cancel));
        Assert.Contains("not ready after 1 ", error.Message, StringComparison.Ordinal);
    }

    private sealed class BlockedService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_host_can_run_its_own_migrations_without_recording_logs_or_requests()
    {
        static async Task<DateTime> FirstMigrationAsync(PortaqorTestHost host)
        {
            await using var database = NpgsqlDataSource.Create(host.ConnectionString);
            await using var command = database.CreateCommand("SELECT min(applied_at) FROM portaqor.schema_version");
            return Assert.IsType<DateTime>(await command.ExecuteScalarAsync(Cancel));
        }

        await using var usual = await PortaqorTestHost.StartAsync(p => p.Add<OrderModule>(), Orders, Cancel);
        var options = Orders with
        {
            UseDatabaseTemplate = false, MinimumLogLevel = LogLevel.None,
            DataverseRequests = new() { Limit = 0 }, PortalRequests = new() { Limit = 0 }, EventTimeout = TimeSpan.FromSeconds(2),
        };
        await using var isolated = await PortaqorTestHost.StartAsync(p => p.Add<OrderModule>(), options, Cancel);
        Assert.True(await FirstMigrationAsync(isolated) > await FirstMigrationAsync(usual));
        using var http = new HttpClient();
        using var answer = await http.GetAsync(isolated.Portal.PublicKeyUrl, Cancel);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Empty(isolated.Portal.Requests);
        Assert.Empty(isolated.Dataverse.Requests.All);
        Assert.NotEmpty(usual.Dataverse.Requests.All);
        Assert.Empty(isolated.Logs);
        await using var stream = await isolated.PageClient(isolated.Dataverse.Contact("Ada", role: "Order Manager")).FollowAsync("orders", "all", Cancel);
        var error = await Assert.ThrowsAsync<PortaqorTestException>(() => stream.NextAsync("never", Cancel));
        Assert.Contains("2 seconds", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Access_caching_can_be_tested_as_in_production()
    {
        await using var host = await PortaqorTestHost.StartAsync(p => p.Add<OrderModule>(), Orders with { ClearAccessOnChange = false, LogLimit = 1 }, Cancel);
        var visitor = host.Dataverse.Contact("Ada");
        var page = host.PageClient(visitor);
        var order = host.Dataverse.Add("smp_order", new { smp_name = "O-1" });
        Task RenameAsync() => page.CallAsync<None>("order.rename", new { orderId = order, name = "Changed" }, Cancel);
        Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<PageException>(RenameAsync)).Status);
        host.Site.Assign(visitor, host.Dataverse.Rows("adx_webrole").Single(row => row["adx_name"] as string == "Order Manager").Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<PageException>(RenameAsync)).Status);
        Assert.Single(host.Logs);
        Assert.Equal("O-1", host.Dataverse.Find("smp_order", order)!["smp_name"]);

        // The grant exists. A fresh instance without the cached decision can use it.
        await using var fresh = await host.StartAnotherAsync(Cancel);
        await fresh.PageClient(visitor).CallAsync<None>("order.rename", new { orderId = order, name = "Changed" }, Cancel);
        Assert.Equal("Changed", host.Dataverse.Find("smp_order", order)!["smp_name"]);
    }

    [Fact]
    public async Task Each_instance_keeps_the_certificate_it_started_with()
    {
        static string PathOf(PortaqorTestHost host) => host.Services.GetRequiredService<IConfiguration>()["Portaqor:Sites:customers:PublicKeys:0"]!;

        await using var first = await PortaqorTestHost.StartAsync(p => p.Add<OrderModule>(), Orders, Cancel);
        var original = await File.ReadAllTextAsync(PathOf(first), Cancel);
        await using var second = await first.StartAnotherAsync(Cancel);
        Assert.Equal(original, await File.ReadAllTextAsync(PathOf(second), Cancel));
        first.Portal.Rotate();
        await using var third = await first.StartAnotherAsync(Cancel);
        Assert.NotEqual(original, await File.ReadAllTextAsync(PathOf(third), Cancel));
        Assert.Equal(original, await File.ReadAllTextAsync(PathOf(first), Cancel));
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
                INSERT INTO portaqor.sample VALUES ('to zoë "z" <quill>!', '{"a":[{"b":"Zoë \"Z\" <Quill>"}]}', convert_to('Zoë "Z" <Quill>', 'UTF8'));
                CREATE TABLE portaqor."extra;table" AS
                    SELECT jsonb_build_object('Zoë "Z" <Quill>', 1) AS nested, repeat('x', 50000) || 'Zoë "Z" <Quill>' AS large
                """);
            await command.ExecuteNonQueryAsync(Cancel);
        }

        var error = Assert.Throws<PortaqorTestException>(() => env.AssertNotStored("Zoë \"Z\" <Quill>"));
        Assert.EndsWith("is stored in portaqor.\"extra;table\".large, portaqor.\"extra;table\".nested, portaqor.sample.as_bytes, portaqor.sample.as_json, portaqor.sample.as_text.", error.Message, StringComparison.Ordinal);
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

    private static async Task<long> WorkersOfAsync(PortaqorTestHost env, Guid job)
    {
        await using var database = NpgsqlDataSource.Create(env.ConnectionString);
        await using var command = database.CreateCommand("SELECT count(DISTINCT detail->>'worker') FROM portaqor.job_timeline WHERE job_id = $1 AND kind = 'started'");
        command.Parameters.AddWithValue(job);
        return (long)(await command.ExecuteScalarAsync(Cancel))!;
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
