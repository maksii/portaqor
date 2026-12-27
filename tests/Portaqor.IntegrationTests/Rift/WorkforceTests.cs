using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Portaqor.TestKit;
using Sample.Integration;
using Sample.Orders;

namespace Portaqor.IntegrationTests.Rift;

public sealed class WorkforceTests(PostgresFixture postgres)
{
    private const string Key = "invented-workforce-plugin-key-0123456789";

    [Fact]
    public async Task With_an_issuer_only_the_registered_application_can_submit_a_review()
    {
        using var signer = RSA.Create(2048);
        var folder = Directory.CreateTempSubdirectory("pq-workforce-");
        try
        {
            var file = Path.Combine(folder.FullName, "issuer.pem");
            await File.WriteAllTextAsync(file, signer.ExportSubjectPublicKeyInfoPem(), RiftWorld.Token);
            var tenant = Guid.NewGuid().ToString("D");
            var client = Guid.NewGuid().ToString("D");
            var issuer = $"https://login.microsoftonline.com/{tenant}/v2.0";
            const string Audience = "api://portaqor";
            await using var world = await StartAsync(new()
            {
                ["Portaqor:Callers:workforce:Issuer"] = issuer,
                ["Portaqor:Callers:workforce:Audience"] = Audience,
                ["Portaqor:Callers:workforce:ClientIds:0"] = client,
                ["Portaqor:Callers:workforce:PublicKeys:0"] = file,
            });
            var review = Review(world.Dataverse);
            Task<Answer> SubmitAsync(string app)
            {
                var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
                {
                    Issuer = issuer,
                    Audience = Audience,
                    Expires = DateTime.UtcNow.AddMinutes(5),
                    Claims = new Dictionary<string, object> { ["azp"] = app, ["tid"] = tenant },
                    SigningCredentials = new SigningCredentials(new RsaSecurityKey(signer), SecurityAlgorithms.RsaSha256),
                });
                return world.SendAsync("workforce", "order.review", JsonSerializer.Serialize(review), ("Authorization", $"Bearer {token}"));
            }

            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(world, review)).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await SubmitAsync(Guid.NewGuid().ToString("D"))).Status);
            Assert.Equal((0, 0), await world.CountAsync());
            Assert.Equal(HttpStatusCode.Accepted, (await SubmitAsync(client)).Status);
            await world.WaitForJobsAsync("succeeded", 2);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Repeated_submission_keeps_the_initiator_and_notifies_only_the_order_desk_following_that_order()
    {
        await using var world = await StartAsync();
        var review = Review(world.Dataverse);
        var answers = await Task.WhenAll(SendAsync(world, review), SendAsync(world, review));
        Assert.All(answers, answer => Assert.Equal(HttpStatusCode.Accepted, answer.Status));
        var reference = Assert.Single(answers.Select(answer => answer.Reference).Distinct());
        await world.WaitForJobsAsync("succeeded", 2);
        Assert.Equal(reference, (await SendAsync(world, review)).Reference);
        Assert.Equal((1, 2), await world.CountAsync());
        Assert.Equal(2, await world.ScalarAsync<long>("""
            SELECT count(*) FROM portaqor.job
            WHERE environment = 'main' AND site = 'customers' AND originator_kind = 'system'
              AND originator_name = 'workforce' AND contact_id IS NULL AND reference = $1 AND input = $2::jsonb
            """, reference, JsonSerializer.Serialize(review)));
        Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.event WHERE subject = 'order.review.requested'"));
        Assert.True(await world.ScalarAsync<bool>("""
            SELECT kind = 'audience' AND topic = $1 AND contact_id IS NULL
              AND payload = '{"roles":["Order Desk"],"contacts":[],"data":{}}'::jsonb
            FROM portaqor.event WHERE subject = 'order.review.requested'
            """, $"main/customers/audience/order/{review.OrderId:D}"));
        var application = world.Dataverse.Applications.Single(app => app.Name == "jobs").UserId;
        Assert.All(world.Dataverse.Requests.For("smp_order"), request => Assert.Equal(application, request.ActingUser));
        Assert.Empty(world.Dataverse.Requests.Writes);
    }

    [Fact]
    public async Task The_caller_organization_and_all_four_ids_are_required_before_storage()
    {
        await using var world = await StartAsync();
        var review = Review(world.Dataverse);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(world, review, "wrong")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(world, review with { OrganizationId = Guid.NewGuid() })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(world, review with { OrganizationId = Guid.Empty })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(world, review with { InitiatingUserId = Guid.Empty })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(world, review with { OrderId = Guid.Empty })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(world, review with { RequestId = Guid.Empty })).Status);
        Assert.Equal((0, 0), await world.CountAsync());
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("application")]
    [InlineData("portal")]
    [InlineData("other owner")]
    [InlineData("closed")]
    [InlineData("inactive")]
    [InlineData("missing")]
    public async Task A_review_outside_the_initiators_scope_never_starts_the_named_job(string change)
    {
        await using var world = await StartAsync();
        var d = world.Dataverse;
        var review = Review(d);
        switch (change)
        {
            case "disabled": d.Update("systemuser", review.InitiatingUserId, new { isdisabled = true }); break;
            case "application": d.Update("systemuser", review.InitiatingUserId, new { applicationid = Guid.NewGuid() }); break;
            case "portal": d.Update("systemuser", review.InitiatingUserId, new { systemmanagedusertype = 1 }); break;
            case "other owner": review = review with { InitiatingUserId = d.User("Colleague", Guid.NewGuid()) }; break;
            case "closed": d.Update("smp_order", review.OrderId, new { smp_status = (int)OrderStatus.Closed }); break;
            case "inactive": d.Update("smp_order", review.OrderId, new { statecode = 1 }); break;
            case "missing": review = review with { OrderId = Guid.NewGuid() }; break;
        }

        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(world, review)).Status);
        await world.WaitForJobsAsync("denied", 1);
        Assert.Equal((1, 1), await world.CountAsync());
        Assert.Equal(0, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.event WHERE subject = 'order.review.requested'"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_worker_rechecks_the_initiator_after_an_outage(bool revoked)
    {
        await using var world = await StartAsync();
        var review = Review(world.Dataverse);
        // The hook can authorize the job. A 500 on the worker's check goes straight to the job retry.
        var checks = 0;
        world.Dataverse.Faults.Add(Fault.Error(500, "0x80040216", "Unavailable"), request =>
            request.Table == "smp_order" && request.DecodedAddress.Contains("owninguser", StringComparison.Ordinal)
            && Interlocked.Increment(ref checks) > 1);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(world, review)).Status);
        await Eventually.PassesAsync(async () => Assert.Equal(1, await world.ScalarAsync<long>("""
            SELECT count(*) FROM portaqor.job WHERE job_type = 'workforce.review' AND attempt > 0 AND state = 'queued'
            """)), TimeSpan.FromSeconds(20));
        Assert.Equal(0, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.event WHERE subject = 'order.review.requested'"));
        if (revoked) world.Dataverse.Update("systemuser", review.InitiatingUserId, new { isdisabled = true });
        world.Dataverse.Faults.Clear();
        await world.ExecuteAsync("UPDATE portaqor.job SET run_after = now() WHERE state = 'queued'");
        await world.WaitForJobsAsync(revoked ? "denied" : "succeeded", revoked ? 1 : 2);
        Assert.Equal((1, 2), await world.CountAsync());
        Assert.Equal(revoked ? 0 : 1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.event WHERE subject = 'order.review.requested'"));
    }

    private Task<RiftWorld> StartAsync(Dictionary<string, string?>? settings = null)
    {
        settings ??= [];
        settings["Portaqor:Callers:workforce:KeyHashes"] = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key)))}";
        return RiftWorld.StartAsync(postgres, p =>
        {
            p.Scope("order").OnRecord("smp_order").Allow(Rule.Baseline());
            OrderReview.Register(p, ["customers"], name => name == "workforce", workforceOAuth: settings.ContainsKey("Portaqor:Callers:workforce:Issuer"));
        }, new ProductOptions
        {
            Settings = settings,
            Prepare = site => site.Dataverse.Table("smp_Order", table => table.Choice("smp_Status",
                ((int)OrderStatus.Open, "Open"), ((int)OrderStatus.Closed, "Closed")), name: "smp_Number"),
        });
    }

    private static ReviewSubmitted Review(FakeDataverse d)
    {
        var user = d.User("Reviewer", Guid.NewGuid());
        var order = d.Add("smp_order", new { smp_number = "SO-1001", smp_status = (int)OrderStatus.Open, owninguser = user });
        return new ReviewSubmitted(d.OrganizationId, user, order, Guid.NewGuid());
    }

    private static Task<Answer> SendAsync(RiftWorld world, ReviewSubmitted review, string key = Key) =>
        world.SendAsync("workforce", "order.review", JsonSerializer.Serialize(review), ("x-api-key", key));
}
