using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.PageCalls.CaseWorld;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>What the answer of an outside service does to a job, and what of it is kept.</summary>
public sealed class ServiceAnswerTests(PostgresFixture postgres)
{
    private const string OrderMarker = "private-order-4711";
    private const string Private = $"Order {OrderMarker} of Ada Example, see https://erp.example.com/orders?key=t0ken";

    [Theory]
    [InlineData(400, "failed 1 0", 1)]
    [InlineData(302, "failed 1 0", 1)]
    [InlineData(401, "failed 1 0", 1)]
    [InlineData(413, "failed 1 0", 1)]
    [InlineData(425, "failed 1 0", 1)]
    [InlineData(500, "failed 2 2", 2)]
    [InlineData(408, "queued 1 0", 1)]
    public async Task A_refusal_ends_the_job_at_once_and_an_error_after_its_attempts(int status, string expected, int requests)
    {
        await using var service = await FakeService.StartAsync();
        service.Script.Always(Reply.Status(status, Private, headers: [("Location", "https://elsewhere.example.com/?key=t0ken"), ("Retry-After", "600")]));
        // Everything is real here, because each part of the product could keep the text.
        await using var product = await Product.StartAsync(postgres, p =>
        {
            p.Service("erp", ServiceSignIn.None());
            p.Job<Shipment, None>("order.ship").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Attempts(2).Handle(async (context, input, cancel) =>
            {
                using var content = new StringContent(input.Number);
                using var answer = (await context.Service("erp").PostAsync("orders?key=t0ken", content, cancel)).EnsureAccepted("Ship order");
                return None.Value;
            });
        }, new ProductOptions
        {
            Settings = new Dictionary<string, string?> { ["Portaqor:Services:erp:Url"] = service.Url.AbsoluteUri, ["Portaqor:Services:erp:AllowedNetworks:0"] = "127.0.0.0/8" },
            Prepare = site => site.Dataverse.Add("contact", Ada, new { fullname = "Ada" }),
        });
        using var test = new Storage.TestDatabase(product.Database);

        var portal = product.Site.Portal;
        Assert.Equal(202, (await new PageCall(product.Url, product.Site.Name, portal.Url, portal.Token(Ada), "jobs/order.ship", new Shipment("SO-1")).SendAsync()).Status);

        await Eventually.PassesAsync(async () =>
        {
            // The pause before the second attempt is of no interest here. The one that the service asked for stays.
            await test.ExecuteAsync("UPDATE portaqor.job SET run_after = now() - interval '5 seconds' WHERE state = 'queued' AND failures = 1");
            Assert.Equal(expected, await test.ScalarAsync("SELECT state || ' ' || attempt || ' ' || failures FROM portaqor.job"));
        }, TimeSpan.FromSeconds(30));
        // The journal writes a moment later.
        var stored = "";
        await Eventually.PassesAsync(async () =>
        {
            stored = await Product.StoredAsync(product.Database);
            Assert.Contains($"Ship order: the service answered {status}.", stored, StringComparison.Ordinal);
        }, TimeSpan.FromSeconds(30));

        Assert.Equal(requests, service.Requests.Count);
        foreach (var secret in (string[])[OrderMarker, "Ada Example", "t0ken", "erp.example.com", "elsewhere", service.Url.Authority])
        {
            Assert.DoesNotContain(secret, stored, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, product.Logs.ToString(), StringComparison.Ordinal);
        }
    }

    public sealed record Shipment(string Number);
}
