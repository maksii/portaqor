using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Portaqor.TestKit;
using Sample.Integration;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>Two ways of running the sample system job, ending at the fixed unbound action in the simulated Dataverse.</summary>
public sealed class DataverseActionTests(PostgresFixture postgres)
{
    private const string PluginKey = "invented-review-plugin-key-0123456789";
    private const string WebhookKey = "invented-review-webhook-key-0123456789";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Repeated_delivery_starts_one_system_job_which_calls_the_registered_action(bool native)
    {
        await using var world = await StartAsync();
        var received = new ConcurrentQueue<JsonObject>();
        world.Dataverse.Action("smp_ReviewOrder", parameters =>
        {
            received.Enqueue(parameters);
            return new JsonObject();
        });
        var order = Guid.NewGuid();
        var request = Guid.NewGuid();
        var caller = native ? "reviews" : "plugin";
        var payload = native ? Webhook(world, order, request) : new JsonObject { ["OrderId"] = order, ["RequestId"] = request, ["Job"] = "extra-marker" };
        var header = native ? ("x-portaqor-key", WebhookKey) : ("x-api-key", PluginKey);
        Task<Answer> SendAsync() => world.SendAsync(caller, "order.review", payload.ToJsonString(), header);

        var answers = await Task.WhenAll(SendAsync(), SendAsync());
        Assert.All(answers, answer => Assert.Equal(HttpStatusCode.Accepted, answer.Status));
        var reference = Assert.Single(answers.Select(answer => answer.Reference).Distinct());
        await world.WaitForJobsAsync("succeeded", 2);
        Assert.Equal(reference, (await SendAsync()).Reference);
        Assert.Equal((1, 2), await world.CountAsync());
        Assert.Equal(2, await world.ScalarAsync<long>("""
            SELECT count(*) FROM portaqor.job
            WHERE environment = 'main' AND site = 'customers' AND originator_kind = 'system'
              AND originator_name = $1 AND contact_id IS NULL AND reference = $2
            """, caller, reference));
        var id = native
            ? $"{(Guid)payload["OrganizationId"]!}|{(Guid)payload["OperationId"]!}|{(Guid)payload["OwningExtension"]!["Id"]!}|smp_RequestReview"
            : request.ToString("D");
        Assert.Equal(id, await world.ScalarAsync<string>("SELECT event_id FROM portaqor.incoming_event"));
        var sent = Assert.Single(received);
        Assert.Equal(2, sent.Count);
        Assert.Equal(order, (Guid)sent["OrderId"]!);
        Assert.Equal(request, (Guid)sent["RequestId"]!);
        Assert.DoesNotContain("extra-marker", await world.DumpAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain("extra-marker", world.Product.Logs.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_registered_system_cannot_start_the_review_job()
    {
        var refused = new TaskCompletionSource<ErrorCode>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var world = await RiftWorld.StartAsync(postgres, p =>
        {
            OrderReview.Register(p, ["customers"], name => name == "plugin");
            p.Caller("partner", CallerSignIn.ApiKey("x-api-key")).Event<ReviewRequested>("order.review")
                .EventId(input => input.RequestId.ToString("D")).Handle(async (context, input, cancel) =>
                {
                    try { await context.Jobs.StartAsync("order.review", input, cancel); }
                    catch (PortaqorException error) { refused.TrySetResult(error.Code); }
                });
        }, new() { ["Portaqor:Callers:plugin:KeyHashes"] = Hash(PluginKey), ["Portaqor:Callers:partner:KeyHashes"] = Hash(WebhookKey) }, runsJobs: true);

        var payload = new JsonObject { ["OrderId"] = Guid.NewGuid(), ["RequestId"] = Guid.NewGuid() };
        var response = await world.SendAsync("partner", "order.review", payload.ToJsonString(), ("x-api-key", WebhookKey));
        Assert.Equal(HttpStatusCode.Accepted, response.Status);
        await world.WaitForJobsAsync("succeeded", 1);
        Assert.Equal(ErrorCode.Denied, await refused.Task.WaitAsync(TimeSpan.FromSeconds(5), RiftWorld.Token));
        Assert.Equal((1, 1), await world.CountAsync());
    }

    [Fact]
    public async Task Starting_a_named_job_checks_its_business_rule_against_the_mapped_input()
    {
        await using var world = await RiftWorld.StartAsync(postgres, p =>
        {
            p.Caller("plugin", CallerSignIn.ApiKey("x-api-key")).Event<ReviewRequested>("order.review")
                .EventId(input => input.RequestId.ToString("D")).Starts("review", input => new Order(input.OrderId));
            p.Job<Order, None>("review").WithoutRecord("Only for an approved order.")
                .Allow(Rule.All(Rule.Callers("plugin"), Rule.Custom<Approved>()))
                .Handle((_, _, _) => Task.FromResult(None.Value));
        }, new() { ["Portaqor:Callers:plugin:KeyHashes"] = Hash(PluginKey) }, runsJobs: true);

        Task<Answer> RequestAsync(Guid order) => world.SendAsync("plugin", "order.review",
            new JsonObject { ["OrderId"] = order, ["RequestId"] = Guid.NewGuid() }.ToJsonString(), ("x-api-key", PluginKey));
        Assert.Equal(HttpStatusCode.Accepted, (await RequestAsync(Guid.NewGuid())).Status);
        await world.WaitForJobsAsync("denied", 1);
        Assert.Equal((1, 1), await world.CountAsync());
        Assert.Equal(HttpStatusCode.Accepted, (await RequestAsync(Approved.Id)).Status);
        await world.WaitForJobsAsync("succeeded", 2);
        Assert.Equal((2, 3), await world.CountAsync());
    }

    public sealed record Order(Guid Id);

    public sealed class Approved : IAccessEvaluator
    {
        public static Guid Id { get; } = Guid.NewGuid();

        public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) =>
            Task.FromResult(question.Input is Order order && order.Id == Id ? AccessAnswer.Allow() : AccessAnswer.Deny("Approval missing."));
    }

    [Fact]
    public async Task The_native_receiver_requires_its_organization_action_and_declared_parameters()
    {
        await using var world = await StartAsync();
        var valid = Webhook(world, Guid.NewGuid(), Guid.NewGuid());
        Task<Answer> SendAsync(JsonObject body, string key = WebhookKey) =>
            world.SendAsync("reviews", "order.review", body.ToJsonString(), ("x-portaqor-key", key));

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(valid, PluginKey)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await world.SendAsync("reviews", "orders.close", valid.ToJsonString(), ("x-portaqor-key", WebhookKey))).Status);
        foreach (var change in new Action<JsonObject>[]
        {
            body => body["MessageName"] = "smp_ReviewOrder",
            body => body["MessageName"] = "smp_requestreview",
            body => body["PrimaryEntityName"] = "smp_order",
            body => body["PrimaryEntityId"] = Guid.NewGuid(),
            body => body.Remove("InputParameters"),
            body => body["InputParameters"] = new JsonArray(),
            body => body["InputParameters"]![0]!["key"] = "orderId",
            body => body["InputParameters"]![0]!["value"] = Guid.Empty,
            body => body["InputParameters"]![0]!["value"] = "invalid",
            body => body["InputParameters"]!.AsArray().Add(body["InputParameters"]![0]!.DeepClone()),
            body => body["OperationId"] = Guid.Empty,
            body => body["OwningExtension"]!["Id"] = Guid.Empty,
        })
        {
            var body = valid.DeepClone().AsObject();
            change(body);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(body)).Status);
        }

        var copy = valid.DeepClone().AsObject();
        copy["OrganizationId"] = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(copy)).Status);
        valid["InitiatingUserId"] = world.Dataverse.Applications.Single(app => app.Name == "jobs").UserId;
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(valid)).Status);
        Assert.Equal((0, 0), await world.CountAsync());
    }

    private Task<RiftWorld> StartAsync() => RiftWorld.StartAsync(postgres, p => OrderReview.Register(p, ["customers"], name => name is "plugin" or "reviews"),
        new() { ["Portaqor:Callers:plugin:KeyHashes"] = Hash(PluginKey), ["Portaqor:Callers:reviews:KeyHashes"] = Hash(WebhookKey) }, runsJobs: true);

    private static string Hash(string key) => $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))}";

    // Invented RemoteExecutionContext in the key/value format documented by Microsoft.
    private static JsonObject Webhook(RiftWorld world, Guid order, Guid request) => new()
    {
        ["OrganizationId"] = world.Dataverse.OrganizationId, ["OperationId"] = Guid.NewGuid(), ["RequestId"] = null,
        ["OwningExtension"] = new JsonObject { ["Id"] = Guid.NewGuid() },
        ["MessageName"] = "smp_RequestReview", ["PrimaryEntityName"] = "none", ["PrimaryEntityId"] = Guid.Empty,
        ["Depth"] = 1, ["InitiatingUserId"] = Guid.NewGuid(), ["OperationCreatedOn"] = "/Date(1797933600000+0000)/",
        ["InputParameters"] = new JsonArray(
            new JsonObject { ["key"] = "OrderId", ["value"] = order },
            new JsonObject { ["key"] = "RequestId", ["value"] = request },
            new JsonObject { ["key"] = "Private", ["value"] = "extra-marker" }),
        ["SharedVariables"] = new JsonArray(new JsonObject { ["key"] = "tag", ["value"] = "extra-marker" }),
    };
}
