using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Rift;

public sealed class PluginEnvelopeTests(PostgresFixture postgres)
{
    private const string Key = "sample-step-key-with-at-least-32-characters";
    private readonly ConcurrentQueue<Request> _received = new();

    public sealed record Request(Guid OrganizationId, Guid InitiatingUserId, Guid RequestId) : IDataversePluginEvent;

    [Fact]
    public async Task Repeated_calls_are_scoped_to_the_initiating_user_and_organization()
    {
        await using var world = await StartAsync(run: true);
        var request = new Request(world.Dataverse.OrganizationId, Guid.NewGuid(), Guid.NewGuid());
        var other = request with { InitiatingUserId = Guid.NewGuid() };
        var first = await Task.WhenAll(SendAsync(world, request), SendAsync(world, request));
        Assert.All(first, response => Assert.Equal(HttpStatusCode.Accepted, response.Status));
        Assert.Equal(first[0].Reference, first[1].Reference);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(world, other)).Status);
        await world.WaitForJobsAsync("succeeded", 2);
        Assert.Equal((2, 2), await world.CountAsync());
        Assert.Equal(2, _received.Count);
        Assert.Contains(request, _received);
        Assert.Contains(other, _received);
        Assert.Equal(0L, await world.ScalarAsync<long>(
            "SELECT count(*) FROM portaqor.incoming_event WHERE event_id LIKE $1 OR contact_id IS NOT NULL", $"%{request.InitiatingUserId}%"));
    }

    [Fact]
    public async Task Refuse_invalid_or_misrouted_requests_before_storage()
    {
        await using var world = await StartAsync();
        var request = new Request(world.Dataverse.OrganizationId, Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(world, request, "not-the-key")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(world, request with { OrganizationId = Guid.NewGuid() })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(world, request with { InitiatingUserId = Guid.Empty })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(world, request with { RequestId = Guid.Empty })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(world, new { request.OrganizationId, request.RequestId })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(world, new
        {
            request.OrganizationId, request.InitiatingUserId, request.RequestId, contactId = Guid.NewGuid(),
        })).Status);
        Assert.Equal((0, 0), await world.CountAsync());
    }

    [Fact]
    public async Task Changing_the_registration_or_the_stored_initiator_cannot_change_who_requested_work()
    {
        string database;
        await using (var receiver = await StartAsync())
        {
            database = receiver.Product.Database;
            var request = new Request(receiver.Dataverse.OrganizationId, Guid.NewGuid(), Guid.NewGuid());
            Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(receiver, request)).Status);
            await receiver.ExecuteAsync("UPDATE portaqor.job SET input = jsonb_set(input, '{initiatingUserId}', to_jsonb(gen_random_uuid()))");
            Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(receiver, request with { RequestId = Guid.NewGuid() })).Status);
            await receiver.ExecuteAsync("UPDATE portaqor.job SET job_version = 2 WHERE input ->> 'initiatingUserId' = $1", request.InitiatingUserId.ToString("D"));
        }

        await using var worker = await StartAsync(database, run: true);
        await worker.WaitForJobsAsync("denied", 2);
        Assert.Empty(_received);
    }

    private Task<RiftWorld> StartAsync(string? database = null, bool run = false) => RiftWorld.StartAsync(postgres, p =>
        p.Caller("step", CallerSignIn.ApiKey("X-Key")).DataversePlugin<Request>("submit").Handle((_, input, _) =>
        {
            _received.Enqueue(input);
            return Task.CompletedTask;
        }),
        new() { ["Portaqor:Callers:step:KeyHashes"] = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key)))}" },
        database: database, runsJobs: run);

    private static Task<Answer> SendAsync(RiftWorld world, object input, string key = Key) =>
        world.SendAsync("step", "submit", JsonSerializer.Serialize(input, JsonSerializerOptions.Web), ("X-Key", key));
}
