using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.IntegrationTests.Echo;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>A job that closes its own record: allowed for open ones, and not stopped by what it did itself.</summary>
public sealed class StartRuleTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.CreateVersion7();
    private static readonly Guid Order = Guid.CreateVersion7();

    private readonly TaskCompletionSource _closed = new(), _go = new();
    private Guid _role;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task<Product> StartAsync() => Product.StartAsync(postgres, p =>
    {
        p.Scope("order").OnRecord("smp_order").Allow(Rule.Baseline());
        p.Job<CaseInput, None>("order.close").OnRecord("smp_order", input => input.CaseId, Privilege.Write).Writes("smp_state").Allow(Rule.Baseline()).AllowStart(Rule.Where("smp_state = 1"))
            .StartableByPages().Resubmittable().OnEnded(async (context, input, token) =>
            {
                if (context.Outcome != JobEnd.Denied) return;
                await context.StepAsync("release", (_, stop) => context.AsApplication("Release an interrupted order.")
                    .UpdateAsync("smp_order", input.CaseId, new { smp_state = 1 }, stop), token);
            })
            .Handle(async (context, input, token) =>
            {
                await context.StepAsync("close", (_, stop) => context.Record.UpdateAsync(new { smp_state = 2 }, stop), token);
                _closed.TrySetResult();
                await _go.Task.WaitAsync(token);
                await context.Live.ChangedAsync("order", input.CaseId.ToString("D"), token);
                return None.Value;
            });
    }, new ProductOptions { Prepare = Prepare, Services = services => services.AddSingleton(new EngineTimes { CheckAccessEvery = TimeSpan.FromSeconds(1), AccessAge = TimeSpan.FromSeconds(0.5) }), Settings = new Dictionary<string, string?> { ["Portaqor:Decisions:MaxAge"] = "00:00:01" } });

    private void Prepare(ProductSite site)
    {
        site.Dataverse.Table("smp_Order", table => table.Integer("smp_State").Lookup("smp_ContactId", "contact", "smp_contact_smp_order"), name: "smp_Name");
        site.Dataverse.Add("contact", Ada, new { fullname = "Ada" });
        site.Dataverse.Add("smp_order", Order, new { smp_name = "O-1", smp_state = 1, smp_contactid = Ada });
        _role = site.Website.Role("Agent");
        site.Website.Permission("own", "smp_order", Scope.Contact, Rights.Read | Rights.Write, [_role], "smp_contact_smp_order");
        site.Website.Assign(Ada, _role);
    }

    private static Task<PageAnswer> CloseAsync(Product product) =>
        new PageCall(product.Url, product.Site.Name, product.Site.Portal.Url, product.Site.Portal.Token(Ada), "jobs/order.close", new { caseId = Order }).SendAsync();

    private static Task EndsAsync(Product product, string id, string state) => Eventually.PassesAsync(async () =>
    {
        await using var source = NpgsqlDataSource.Create(product.Database);
        await using var command = source.CreateCommand("SELECT state FROM portaqor.job WHERE id = $1");
        command.Parameters.AddWithValue(Guid.Parse(id));
        Assert.Equal(state, await command.ExecuteScalarAsync(Token));
    });

    [Fact]
    public async Task It_finishes_tells_the_followers_and_cannot_start_again()
    {
        await using var product = await StartAsync();
        await EchoWorld.IsReadingAsync(product);
        await using var stream = await PageStream.OpenAsync(product.Client(Ada), "customers", new { scopes = new[] { new { name = "order", key = Order.ToString("D") } } });
        await stream.UntilAsync("ready");
        var started = await CloseAsync(product);
        Assert.True(started.Status == 202, started.Text);
        await _closed.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);

        // The page hears at once that it is too late, not from a job that fails.
        var late = await CloseAsync(product);
        Assert.Equal((403, "denied"), (late.Status, late.Json.GetProperty("code").GetString()));

        // Several decisions later the job still has its access.
        await Task.Delay(TimeSpan.FromSeconds(3), Token);
        _go.TrySetResult();
        await stream.UntilAsync("changed");
        await EndsAsync(product, started.Json.GetProperty("id").GetString()!, "succeeded");
    }

    [Fact]
    public async Task A_contact_who_loses_the_role_is_still_stopped()
    {
        await using var product = await StartAsync();
        var started = await CloseAsync(product);
        Assert.True(started.Status == 202, started.Text);
        await _closed.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        product.Site.Website.Unassign(Ada, _role);
        await EndsAsync(product, started.Json.GetProperty("id").GetString()!, "denied");
        await Eventually.PassesAsync(() =>
        {
            Assert.Equal(1, product.Site.Dataverse.Find("smp_order", Order)!["smp_state"]);
            return Task.CompletedTask;
        });
    }
}
