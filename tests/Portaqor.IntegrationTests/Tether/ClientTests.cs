using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Calls;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Tether;

/// <summary>Tokens, connections and the budget of an application user.</summary>
public sealed class ClientTests
{
    internal static readonly RowAccess Everything = new RowAccess.Application(RowPredicate.Everything);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    internal static Task<CheckedRow?> ReadAsync(TetherWorld world, CallState? call = null, CancellationToken? token = null) =>
        world.Connection.FindAsync(call ?? world.Call(), Everything, "account", Guid.NewGuid(), ["name"], token ?? Token);

    /// <summary>A world that knows the table already, so that the next request is the one of the test.</summary>
    internal static async Task<TetherWorld> WarmAsync(TimeProvider? time = null, Dictionary<string, string?>? settings = null, Func<DataverseTokenRequest, CancellationToken, Task<DataverseToken>>? token = null, FakeDataverse? dataverse = null)
    {
        var world = await TetherWorld.StartAsync(time: time, settings: settings, token: token, dataverse: dataverse);
        await ReadAsync(world);
        await ReadAsync(world, world.Call(kind: CallKind.Job));
        world.Dataverse.Requests.Clear();
        return world;
    }

    // Tokens -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_token_is_asked_for_once_and_renewed_before_its_end_from_whatever_the_host_reads_then()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var dataverse = await TetherWorld.DataverseAsync();
        // The host reads its secret from a file each time, as the documentation shows.
        var file = Path.GetTempFileName();
        await File.WriteAllTextAsync(file, "first", Token);
        var secrets = new List<string>();
        await using var world = await TetherWorld.StartAsync(dataverse: dataverse, time: time, token: async (_, token) =>
        {
            lock (secrets) secrets.Add(File.ReadAllText(file));
            await Task.Delay(20, token);
            return new DataverseToken(dataverse.Token("pages"), time.GetUtcNow().AddHours(1));
        });

        // Directly, because requests also wait for one question about the table.
        var tokens = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => world.Get<DataverseTokens>().GetAsync(world.Environment, DataversePurpose.Pages, Token).AsTask()));
        Assert.Single(tokens.Distinct());
        await ReadAsync(world);
        Assert.Equal(["first"], secrets);

        // The old token stays in use while the new one is on its way.
        await File.WriteAllTextAsync(file, "second", Token);
        time.Advance(TimeSpan.FromMinutes(56));
        await ReadAsync(world);
        await Eventually.TrueAsync(() => { lock (secrets) return secrets.Count == 2; });
        Assert.Equal(["first", "second"], secrets);
        File.Delete(file);
    }

    [Fact]
    public async Task A_refused_token_is_replaced_once()
    {
        await using var world = await WarmAsync();
        var before = world.TokenRequests;
        world.Dataverse.RevokeTokens();

        await ReadAsync(world);

        Assert.Equal(before + 1, world.TokenRequests);
        Assert.Equal([401, 200], world.Dataverse.Requests.All.Select(request => request.Status));

        world.Dataverse.Faults.Add(Fault.Raw(401, ""), _ => true);
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => ReadAsync(world))).Code);
        Assert.Equal(4, world.Dataverse.Requests.Count);
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("empty")]
    [InlineData("expired")]
    [InlineData("null")]
    public async Task Without_a_token_nothing_is_sent_and_nothing_secret_is_logged(string problem)
    {
        await using var world = await TetherWorld.StartAsync(token: (_, _) => problem switch
        {
            "throws" => throw new InvalidOperationException("client_secret=TOP-SECRET"),
            "empty" => Task.FromResult(new DataverseToken("", DateTimeOffset.UtcNow.AddHours(1))),
            "expired" => Task.FromResult(new DataverseToken("OLD-TOKEN", DateTimeOffset.UtcNow.AddMinutes(-1))),
            _ => Task.FromResult<DataverseToken>(null!),
        });
        var call = world.Call();

        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => ReadAsync(world, call))).Code);
        await Assert.ThrowsAnyAsync<PortaqorException>(() => call.AsApplication("test").CreateAsync("account", new { name = "x" }, Token));

        Assert.Equal(0, world.Dataverse.Requests.Count);
        Assert.False(call.Effects.Possible);
        Assert.DoesNotContain("TOP-SECRET", world.Logs.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("OLD-TOKEN", world.Logs.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_write_to_a_Dataverse_that_never_completes_a_connection_has_no_effect()
    {
        // The system accepts the connections and nobody speaks TLS on them, so none is made within the time for one.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        await using var world = await TetherWorld.StartAsync(settings: new() { ["Portaqor:Environments:main:Url"] = $"https://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}" });
        var call = world.Call();
        var request = Portaqor.Tether.DataverseRequest.Post("accounts", "account", "{}"u8.ToArray()) with { Effect = "creation of a row" };

        var error = await Assert.ThrowsAsync<PortaqorException>(() => world.Get<DataverseClient>().SendAsync(DataverseSender.For(call), request, Token));

        Assert.Equal(ErrorCode.Unavailable, error.Code);
        Assert.False(call.Effects.Possible);
    }

    [Fact]
    public async Task Pages_and_jobs_are_two_users_and_one_does_not_slow_the_other()
    {
        await using var world = await WarmAsync();
        foreach (var (kind, user) in new[]
                 {
                     (CallKind.Operation, "pages"), (CallKind.JobRequest, "pages"), (CallKind.Stream, "pages"), (CallKind.Job, "jobs"), (CallKind.Event, "jobs"), (CallKind.CatchUp, "jobs"),
                     (CallKind.Webhook, "jobs"),
                 })
        {
            world.Dataverse.Requests.Clear();
            await ReadAsync(world, world.Call(kind: kind));
            Assert.Equal(user, Assert.Single(world.Dataverse.Requests.All).Caller);
        }

        // A job is asked to wait two minutes. Pages go on.
        world.Dataverse.Faults.Next(Fault.Throttled(TimeSpan.FromMinutes(2)));
        var job = ReadAsync(world, world.Call(kind: CallKind.Job));
        await Eventually.TrueAsync(() => world.Get<DataverseClient>().Budget(world.Environment, DataversePurpose.Jobs).State.Pause > TimeSpan.Zero);
        await ReadAsync(world).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.False(job.IsCompleted);
        _ = job.ContinueWith(static task => task.Exception, TaskScheduler.Default);
    }

    // The budget -------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(500)]
    public async Task Parallel_requests_stay_at_the_recommended_number(int recommended)
    {
        await using var dataverse = await TetherWorld.DataverseAsync();
        dataverse.Limits.RecommendedRequests = recommended;
        dataverse.Limits.ConcurrentRequests = 1000;
        await using var world = await WarmAsync(dataverse: dataverse);
        var expected = Math.Min(recommended, 52);
        var gate = new TaskCompletionSource();
        dataverse.Faults.Add(Fault.Until(gate.Task), _ => true);

        var reads = Enumerable.Range(0, 80).Select(_ => ReadAsync(world)).ToList();
        await Eventually.TrueAsync(() => dataverse.Requests.Count >= expected);
        await Task.Delay(150, Token);
        Assert.Equal(expected, dataverse.Requests.Count);
        gate.SetResult();
        await Task.WhenAll(reads);

        Assert.Equal(80, dataverse.Requests.Count);
        // Server affinity: no cookie ever comes back.
        Assert.All(dataverse.Requests.All, request => Assert.False(request.Headers.ContainsKey("Cookie")));
    }

    /// <summary>Another instance with the same application user can use up what Dataverse allows at once.</summary>
    [Fact]
    public async Task The_refusal_of_too_many_requests_at_once_lowers_the_number_that_is_sent()
    {
        await using var dataverse = await TetherWorld.DataverseAsync();
        dataverse.Limits.RecommendedRequests = 8;
        await using var world = await WarmAsync(dataverse: dataverse);
        var budget = world.Get<DataverseClient>().Budget(world.Environment, DataversePurpose.Pages);
        await ReadAsync(world);
        Assert.Equal(8, budget.State.Limit);
        dataverse.Limits.ConcurrentRequests = 0;
        var refused = ReadAsync(world);
        await Eventually.TrueAsync(() => budget.State.Limit < 8);
        dataverse.Limits.ConcurrentRequests = 52;
        await refused;

        Assert.InRange(budget.State.Limit, 1, 5);
    }

    [Fact]
    public async Task Waiting_work_is_taken_from_the_sites_in_turn()
    {
        await using var world = await WarmAsync();
        world.Dataverse.Limits.RecommendedRequests = 1;
        await ReadAsync(world);
        world.Dataverse.Requests.Clear();
        var gate = new TaskCompletionSource();
        world.Dataverse.Faults.Next(Fault.Until(gate.Task));

        var many = Enumerable.Range(0, 500).Select(_ => ReadAsync(world, world.Call(site: "customers"))).ToList();
        var budget = world.Get<DataverseClient>().Budget(world.Environment, DataversePurpose.Pages);
        await Eventually.TrueAsync(() => budget.State.Waiting == 499);
        var name = Guid.NewGuid();
        var one = world.Connection.FindAsync(world.Call(site: "partners"), Everything, "account", name, ["name"], Token);
        await Eventually.TrueAsync(() => budget.State.Waiting == 500);
        gate.SetResult();
        await one.WaitAsync(TimeSpan.FromSeconds(5), Token);

        var position = world.Dataverse.Requests.All.Index().Single(item => item.Item.DecodedAddress.Contains(name.ToString("D"), StringComparison.Ordinal)).Index;
        Assert.InRange(position, 1, 3);
        await Task.WhenAll(many);
        Assert.Equal((0, 0), (budget.State.Running, budget.State.Waiting));
    }

    [Fact]
    public async Task Visitors_have_a_smaller_share()
    {
        await using var dataverse = await TetherWorld.DataverseAsync();
        dataverse.Limits.RecommendedRequests = 8;
        await using var world = await WarmAsync(dataverse: dataverse, settings: new() { ["Portaqor:Limits:PublicDataversePercent"] = "25" });
        var gate = new TaskCompletionSource();
        dataverse.Faults.Add(Fault.Until(gate.Task), _ => true);

        var visitors = Enumerable.Range(0, 30).Select(_ => ReadAsync(world, world.Call(isPublic: true))).ToList();
        await Eventually.TrueAsync(() => dataverse.Requests.Count == 2);
        await Task.Delay(100, Token);
        Assert.Equal(2, dataverse.Requests.Count);
        // Contacts still have the rest.
        var contacts = Enumerable.Range(0, 10).Select(_ => ReadAsync(world)).ToList();
        await Eventually.TrueAsync(() => dataverse.Requests.Count == 8);
        gate.SetResult();
        await Task.WhenAll([.. visitors, .. contacts]);
    }

    [Fact]
    public async Task Pages_find_room_when_both_purposes_are_one_user()
    {
        await using var dataverse = await TetherWorld.DataverseAsync();
        await using var world = await WarmAsync(dataverse: dataverse, token: (_, _) => Task.FromResult(new DataverseToken(dataverse.Token("pages"), DateTimeOffset.UtcNow.AddDays(1))));
        var identity = await world.Application.WhoAmIAsync(world.Environment, Token);
        Assert.Equal(identity.PagesUserId, identity.JobsUserId);
        Assert.Equal(dataverse.OrganizationId, identity.OrganizationId);
        dataverse.Requests.Clear();
        await world.Application.WhoAmIAsync(world.Environment, Token);
        Assert.Equal(0, dataverse.Requests.Count);

        var gate = new TaskCompletionSource();
        dataverse.Faults.Add(Fault.Until(gate.Task), _ => true);
        var jobs = Enumerable.Range(0, 10).Select(_ => ReadAsync(world, world.Call(kind: CallKind.Job))).ToList();
        await Eventually.TrueAsync(() => dataverse.Requests.Count == 2);
        var pages = Enumerable.Range(0, 2).Select(_ => ReadAsync(world)).ToList();
        await Eventually.TrueAsync(() => dataverse.Requests.Count == 4);
        gate.SetResult();
        await Task.WhenAll([.. jobs, .. pages]);
    }

    [Fact]
    public async Task A_held_call_keeps_no_place()
    {
        await using var world = await WarmAsync();
        world.Dataverse.Limits.RecommendedRequests = 1;
        await ReadAsync(world);
        world.Dataverse.Requests.Clear();
        var held = world.Call();
        held.Gate.Hold();

        var waiting = ReadAsync(world, held);
        await ReadAsync(world).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, world.Dataverse.Requests.Count);

        held.Gate.Open();
        await waiting;
    }

    [Fact]
    public async Task The_token_never_follows_a_redirect_and_is_never_logged()
    {
        await using var other = await new FakeDataverse("other").StartAsync();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var world = await TetherWorld.StartAsync(
            settings: new() { ["Portaqor:Environments:main:Url"] = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}" },
            token: (_, _) => Task.FromResult(new DataverseToken("THE-TOKEN", DateTimeOffset.UtcNow.AddHours(1))));
        world.Access.IsDetailedOn = true;
        var read = world.Get<DataverseClient>().SendAsync(DataverseSender.For(world.Call()), Portaqor.Tether.DataverseRequest.Get("accounts", "account"), Token);
        using var connection = await listener.AcceptTcpClientAsync(Token);
        var stream = connection.GetStream();
        var buffer = new byte[8192];
        var length = await stream.ReadAsync(buffer, Token);
        Assert.Contains("THE-TOKEN", System.Text.Encoding.ASCII.GetString(buffer, 0, length), StringComparison.Ordinal);
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: {other.Api}accounts\r\nContent-Length: 0\r\n\r\n"), Token);

        Assert.Equal(ErrorCode.Failed, (await Assert.ThrowsAsync<PortaqorException>(() => read.WaitAsync(TimeSpan.FromSeconds(20), Token))).Code);
        Assert.Equal(0, other.Requests.Count);
        Assert.DoesNotContain("THE-TOKEN", world.Logs.ToString(), StringComparison.Ordinal);
    }
}
